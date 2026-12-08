using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using DotRecast.Detour;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using Navmesh.Movement;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Navmesh;

// manager that loads navmesh matching current zone and performs async pathfinding queries
public sealed class NavmeshManager : IDisposable
{
	public bool UseRaycasts = true;
	public bool UseStringPulling = true;

	public string CurrentKey { get; private set; } = ""; // unique string representing currently loaded navmesh
	public Navmesh? Navmesh { get; private set; }
	public NavmeshQuery? Query { get; private set; }
	public event Action<Navmesh?, NavmeshQuery?>? OnNavmeshChanged;

	private volatile float _loadTaskProgress = -1;
	public float LoadTaskProgress => _loadTaskProgress; // negative if load task is not running, otherwise in [0, 1] range

	private CancellationTokenSource? _currentCTS; // this is signalled when mesh is unloaded, all pathfinding tasks that use it are then cancelled
	private Task _lastLoadQueryTask; // we limit the concurrency to max 1 running task (otherwise we'd need multiple Query objects, which aren't lightweight); note that each task completes on main thread!

	private int _numActivePathfinds;
	public bool PathfindInProgress => _numActivePathfinds > 0;
	public int NumQueuedPathfindRequests => _numActivePathfinds > 0 ? _numActivePathfinds - 1 : 0;

	private DirectoryInfo _cacheDir;

	// automatic retry when a load task fails (otherwise navmesh would stay unloaded until the next zone change)
	private static readonly TimeSpan LoadRetryDelay = TimeSpan.FromSeconds(10);
	private const int MaxLoadRetries = 3;
	private DateTime? _loadFailedAt;
	private int _loadFailures;

	// cross-process build lock: when several game clients share the cache dir, only one builds a given mesh, others wait and load the cache
	private static readonly TimeSpan BuildLockTimeout = TimeSpan.FromMinutes(15);
	private static readonly TimeSpan BuildLockPollInterval = TimeSpan.FromMilliseconds(500);

	public unsafe NavmeshManager(DirectoryInfo cacheDir)
	{
		_cacheDir = cacheDir;
		cacheDir.Create(); // ensure directory exists

		// prepare a task with correct task scheduler that other tasks can be chained off
		_lastLoadQueryTask = Service.Framework.Run(() => Log("Tasks kicked off"));
	}

	public void Dispose()
	{
		Log("Disposing");
		ClearState();
	}

	public void Update()
	{
		var curKey = GetCurrentKey();
		if (curKey != CurrentKey)
		{
			// navmesh needs to be reloaded
			if (!Service.Config.AutoLoadNavmesh)
			{
				if (CurrentKey.Length == 0)
					return; // nothing is loaded, and auto-load is forbidden
				curKey = ""; // just unload existing mesh
			}
			Log($"Starting transition from '{CurrentKey}' to '{curKey}'");
			CurrentKey = curKey;
			_loadFailures = 0;
			Reload(true);
			// mesh load is now in progress
		}
		else if (_loadFailedAt is { } failedAt && CurrentKey.Length > 0 && Navmesh == null && _loadTaskProgress < 0 && DateTime.Now - failedAt >= LoadRetryDelay)
		{
			if (_loadFailures <= MaxLoadRetries)
			{
				LogInfo($"Previous load of '{CurrentKey}' failed, retrying (attempt {_loadFailures}/{MaxLoadRetries})");
				Reload(true);
			}
			else
			{
				Service.Log.Error($"[NavmeshManager] Giving up loading '{CurrentKey}' after {_loadFailures} failures; use /vnav reload to try again");
				_loadFailedAt = null;
			}
		}
	}

	public bool Reload(bool allowLoadFromCache)
	{
		ClearState();
		_loadFailedAt = null;
		if (CurrentKey.Length > 0)
		{
			var cts = _currentCTS = new();
			ExecuteWhenIdle(async cancel =>
			{
				try
				{
					await LoadNavmesh(allowLoadFromCache, cancel);
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					// remember failure, Update() will schedule a retry
					++_loadFailures;
					_loadFailedAt = DateTime.Now;
					throw;
				}
			}, cts.Token);
		}
		return true;
	}

	private async Task LoadNavmesh(bool allowLoadFromCache, CancellationToken cancel)
	{
		_loadTaskProgress = 0;

		using var resetLoadProgress = new OnDispose(() => _loadTaskProgress = -1);

		var waitStart = DateTime.Now;

		while (InCutscene)
		{
			if ((DateTime.Now - waitStart).TotalSeconds >= 5)
			{
				waitStart = DateTime.Now;
				Log("waiting for cutscene");
			}
			await Service.Framework.DelayTicks(1, cancel);
		}

		var (cacheKey, scene) = await Service.Framework.Run(() =>
		{
			var scene = new SceneDefinition();
			scene.FillFromActiveLayout();
			var cacheKey = GetCacheKey(scene);
			return (cacheKey, scene);
		}, cancel);

		Log($"Kicking off build for '{cacheKey}' (reload={allowLoadFromCache})");
		var navmesh = await Task.Run(() => BuildNavmesh(scene, cacheKey, allowLoadFromCache, cancel), cancel);
		Log($"Mesh loaded: '{cacheKey}'");
		Navmesh = navmesh;
		Query = new(Navmesh);

		var ff = await FloodFill.GetAsync();
		if (ff.TryLookup(scene.TerritoryID, out var points))
			Prune(points);

		OnNavmeshChanged?.Invoke(Navmesh, Query);
	}

	internal void ReplaceMesh(Navmesh mesh)
	{
		Navmesh = mesh;
		Query = new(Navmesh);
		Log($"Mesh replaced");
		OnNavmeshChanged?.Invoke(Navmesh, Query);
	}

	private static bool InCutscene => Service.Condition[ConditionFlag.WatchingCutscene] || Service.Condition[ConditionFlag.OccupiedInCutSceneEvent];

	public Task<List<Waypoint>> QueryPath(Vector3 from, Vector3 to, bool flying, float range = 0, CancellationToken externalCancel = default, Vector3? avoidCenter = null, float avoidRadius = 0)
	{
		if (_currentCTS == null)
			throw new Exception($"Can't initiate query - navmesh is not loaded");

		// task can be cancelled either by internal request (i.e. when navmesh is reloaded) or external
		var combined = CancellationTokenSource.CreateLinkedTokenSource(_currentCTS.Token, externalCancel);
		++_numActivePathfinds;
		return ExecuteWhenIdle(async cancel =>
		{
			using var autoDisposeCombined = combined;
			using var autoDecrementCounter = new OnDispose(() => --_numActivePathfinds);
			LogInfo($"Kicking off pathfind from {from} to {to}");
			var path = await Task.Run(() =>
			{
				combined.Token.ThrowIfCancellationRequested();
				if (Query == null)
					throw new Exception($"Can't pathfind, navmesh did not build successfully");
				Log($"Executing pathfind from {from} to {to}");
				if (flying)
					return Query.PathfindVolume(from, to, UseRaycasts, UseStringPulling, combined.Token, avoidCenter, avoidRadius);
				// same fast-path as volume: don't pay for avoid filtering when the straight line never enters
				IDtQueryFilter? filter = avoidRadius > 0 && avoidCenter is { } center && NavmeshQuery.SegmentEntersAvoid(from, to, center, avoidRadius)
					? new NavmeshQuery.AvoidRadiusFilter(center, avoidRadius) : null;
				return Query.PathfindMesh(from, to, UseRaycasts, UseStringPulling, range, combined.Token, filter);
			}, combined.Token);
			Log($"Pathfinding done: {path.Count} waypoints");
			return path;
		}, combined.Token);
	}

	public async Task<List<Vector3>> QueryPathBasic(Vector3 from, Vector3 to, bool flying, float range = 0, CancellationToken externalCancel = default, Vector3? avoidCenter = null, float avoidRadius = 0)
	{
		var result = await QueryPath(from, to, flying, range, externalCancel, avoidCenter, avoidRadius);
		return [.. result.Select(w => w.Position)];
	}

	// note: pixelSize should be power-of-2
	public (Vector3 min, Vector3 max) BuildBitmap(List<Vector3> starting, string filename, float pixelSize, AABB? mapBounds = null)
	{
		if (Navmesh == null || Query == null)
			throw new InvalidOperationException($"Can't build bitmap - navmesh creation is in progress");

		bool inBounds(Vector3 vert) => mapBounds is not AABB aabb || vert.X >= aabb.Min.X && vert.Y >= aabb.Min.Y && vert.Z >= aabb.Min.Z && vert.X <= aabb.Max.X && vert.Y <= aabb.Max.Y && vert.Z <= aabb.Max.Z;

		var startPolys = starting.Select(p => Query.FindNearestMeshPoly(p));
		var reachablePolys = Query.FindReachableMeshPolys([.. startPolys]);

		HashSet<long> polysInbounds = [];

		Vector3 min = new(1024), max = new(-1024);
		foreach (var p in reachablePolys)
		{
			Navmesh.Mesh.GetTileAndPolyByRefUnsafe(p, out var tile, out var poly);
			for (int i = 0; i < poly.vertCount; ++i)
			{
				var v = NavmeshBitmap.GetVertex(tile, poly.verts[i]);
				if (!inBounds(v))
					goto cont;

				min = Vector3.Min(min, v);
				max = Vector3.Max(max, v);
				//Service.Log.Debug($"{p:X}.{i}= {v}");
			}

			polysInbounds.Add(p);

		cont:;
		}
		//Service.Log.Debug($"bounds: {min}-{max}");

		var bitmap = new NavmeshBitmap(min, max, pixelSize);
		foreach (var p in polysInbounds)
		{
			bitmap.RasterizePolygon(Navmesh.Mesh, p);
		}
		bitmap.Save(filename);
		Service.Log.Debug($"Generated nav bitmap '{filename}' @ {string.Join(", ", starting)}: {bitmap.MinBounds}-{bitmap.MaxBounds}");
		return (bitmap.MinBounds, bitmap.MaxBounds);
	}

	public void Envelope(Vector3 starting)
	{
		if (Query == null || Navmesh == null)
			return;

		var startPoly = Query.FindNearestMeshPoly(starting);
		var reachablePolys = Query.FindReachableMeshPolys([startPoly]);

		using var mw = new MemoryStream();
		using (var b = new StreamWriter(mw))
		{
			foreach (var p in reachablePolys)
			{
				Navmesh.Mesh.GetTileAndPolyByRefUnsafe(p, out var tile, out var poly);
				for (var i = 0; i < poly.vertCount; i++)
				{
					var v = NavmeshBitmap.GetVertex(tile, poly.verts[i]);
					b.Write($"{v.X:f3},{v.Z:f3};");
				}
				b.Write("\n");
			}

			b.Flush();
		}
		ImGui.SetClipboardText(mw.GetBuffer());
	}

	// if non-empty string is returned, active layout is ready
	private unsafe string GetCurrentKey()
	{
		var layout = LayoutWorld.Instance()->ActiveLayout;
		if (layout == null || layout->InitState != 7 || layout->FestivalStatus is > 0 and < 5)
			return ""; // layout not ready

		var filter = LayoutUtils.FindFilter(layout);
		var filterKey = filter != null ? filter->Key : 0;

		var terrRow = Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(filter != null ? filter->TerritoryTypeId : layout->TerritoryTypeId);

		// CE always has a festival layer (i hope). the non-festival layout is briefly loaded when entering the zone, which triggers a useless mesh build (which is also expensive because the zone is large)
		if (terrRow?.TerritoryIntendedUse.RowId == 60)
		{
			var fest = layout->ActiveFestivals[0];
			if (fest.Id == 0 && fest.Phase == 0)
				return "";
		}

		var sgs = LayoutUtils.GetZoneSharedGroupsEnabled(filter != null ? filter->TerritoryTypeId : layout->TerritoryTypeId);

		return $"{terrRow?.Bg}//{filterKey:X}//{LayoutUtils.FestivalsString(layout->ActiveFestivals)}//{string.Join('.', sgs)}";
	}

	internal static unsafe string GetCacheKey(SceneDefinition scene)
	{
		// note: festivals are active globally, but majority of zones don't have festival-specific layers, so we only want real ones in the cache key
		var layout = LayoutWorld.Instance()->ActiveLayout;
		var filter = LayoutUtils.FindFilter(layout);
		var filterKey = filter != null ? filter->Key : 0;
		var terrId = filter != null ? filter->TerritoryTypeId : layout->TerritoryTypeId;
		var terrRow = Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(terrId);

		static string numbers<T>(IEnumerable<T> nums) where T : INumber<T> => string.Join('.', nums.Select(n => n.ToString("X", CultureInfo.InvariantCulture)));

		return $"{terrRow?.Bg.ToString().Replace('/', '_')}__{filterKey:X}__{numbers(scene.FestivalLayers)}__{numbers(scene.ZoneSGs)}";
	}

	private void ClearState()
	{
		if (_currentCTS == null)
			return; // already cleared

		var cts = _currentCTS;
		_currentCTS = null;
		cts.Cancel();
		Log("Queueing state clear");
		ExecuteWhenIdle(() =>
		{
			Log("Clearing state");
			_numActivePathfinds = 0;
			cts.Dispose();
			OnNavmeshChanged?.Invoke(null, null);
			Query = null;
			Navmesh = null;
		}, default);
	}

	private Navmesh BuildNavmesh(SceneDefinition scene, string cacheKey, bool allowLoadFromCache, CancellationToken cancel)
	{
		Log($"Build task started: '{cacheKey}'");
		var customization = NavmeshCustomizationRegistry.ForTerritory(scene.TerritoryID);
		Log($"Customization for '{scene.TerritoryID}': {customization.GetType()}");

		var layers = scene.FestivalLayers.ToList();

		// try reading from cache
		var cache = new FileInfo($"{_cacheDir.FullName}/{cacheKey}.navmesh");
		if (allowLoadFromCache && TryLoadCache(cache, customization, layers) is { } cached)
			return cached;
		cancel.ThrowIfCancellationRequested();

		// cache is missing or unusable; make sure no other game client is building the same mesh right now
		using var buildLock = AcquireBuildLock(cache, cancel);
		if (allowLoadFromCache && TryLoadCache(cache, customization, layers) is { } builtByOther)
			return builtByOther; // another client finished the build while we were waiting
		cancel.ThrowIfCancellationRequested();

		// build navmesh from scratch
		var builder = new NavmeshBuilder(scene, customization);
		var deltaProgress = 0.99f / (builder.NumTilesX * builder.NumTilesZ);
		builder.BuildTiles(() =>
		{
			_loadTaskProgress += deltaProgress;
			cancel.ThrowIfCancellationRequested();
		});

		WriteCache(cache, builder.Navmesh);
		customization.CustomizeMesh(builder.Navmesh, layers);
		return builder.Navmesh;
	}

	private static Navmesh? TryLoadCache(FileInfo cache, NavmeshCustomization customization, List<uint> layers)
	{
		cache.Refresh();
		if (!cache.Exists)
			return null;
		try
		{
			Log($"Loading cache: {cache.FullName}");
			// allow delete sharing, so that a concurrent rebuild in another client can atomically replace the file
			using var stream = new FileStream(cache.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			using var reader = new BinaryReader(stream);
			var mesh = Navmesh.Deserialize(reader, customization.Version);
			customization.CustomizeMesh(mesh, layers);
			return mesh;
		}
		catch (Exception ex)
		{
			Log($"Failed to load cache: {ex}");
			return null;
		}
	}

	// write to a temporary file, then atomically move it into place, so that other clients never see a partially written cache
	private static void WriteCache(FileInfo cache, Navmesh navmesh)
	{
		var tmp = $"{cache.FullName}.{Environment.ProcessId}.tmp";
		try
		{
			Log($"Writing cache: {cache.FullName}");
			using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
			using (var writer = new BinaryWriter(stream))
				navmesh.Serialize(writer);
			File.Move(tmp, cache.FullName, true);
		}
		catch (Exception ex)
		{
			// failing to write cache is not fatal - mesh is already built and can be used
			Service.Log.Warning($"[NavmeshManager] Failed to write cache {cache.FullName}: {ex}");
			try { File.Delete(tmp); } catch { }
		}
	}

	// cross-process lock: an exclusively opened lock file next to the cache; the OS releases it automatically if the owning process dies
	// returns null if lock could not be acquired (timeout or unexpected error) - in that case caller just builds without lock
	private static FileStream? AcquireBuildLock(FileInfo cache, CancellationToken cancel)
	{
		var lockPath = cache.FullName + ".lock";
		var waitStart = DateTime.Now;
		var lastLog = DateTime.MinValue;
		while (true)
		{
			try
			{
				var lockFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
				if (DateTime.Now - waitStart > BuildLockPollInterval)
					LogInfo($"Acquired build lock after waiting {(DateTime.Now - waitStart).TotalSeconds:f0}s: {lockPath}");
				return lockFile;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// sharing violation (another client holds the lock) or access denied (lock file is being deleted by previous owner)
			}
			catch (Exception ex)
			{
				Service.Log.Warning($"[NavmeshManager] Failed to acquire build lock {lockPath}, building without it: {ex}");
				return null;
			}

			if (DateTime.Now - waitStart > BuildLockTimeout)
			{
				Service.Log.Warning($"[NavmeshManager] Timed out waiting for build lock {lockPath}, building without it");
				return null;
			}
			if (DateTime.Now - lastLog >= TimeSpan.FromSeconds(5))
			{
				lastLog = DateTime.Now;
				LogInfo($"Waiting for another client to finish building '{cache.Name}'");
			}
			cancel.WaitHandle.WaitOne(BuildLockPollInterval);
			cancel.ThrowIfCancellationRequested();
		}
	}

	private void ExecuteWhenIdle(Action task, CancellationToken token)
	{
		var prev = _lastLoadQueryTask;
		_lastLoadQueryTask = Service.Framework.Run(async () =>
		{
			await prev.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			_ = prev.Exception;
			task();
		}, token);
	}

	private void ExecuteWhenIdle(Func<CancellationToken, Task> task, CancellationToken token)
	{
		var prev = _lastLoadQueryTask;
		_lastLoadQueryTask = Service.Framework.Run(async () =>
		{
			await prev.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			_ = prev.Exception;
			var t = task(token);
			await t.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			LogTaskError(t);
		}, token);
	}

	private Task<T> ExecuteWhenIdle<T>(Func<CancellationToken, Task<T>> task, CancellationToken token)
	{
		var prev = _lastLoadQueryTask;
		var res = Service.Framework.Run(async () =>
		{
			await prev.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			_ = prev.Exception;
			var t = task(token);
			await ((Task)t).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			LogTaskError(t);
			return t.Result;
		}, token);
		_lastLoadQueryTask = res;
		return res;
	}

	private static void Log(string message) => Service.Log.Debug($"[NavmeshManager] [{Environment.CurrentManagedThreadId}] {message}");
	private static void LogInfo(string message) => Service.Log.Info($"[NavmeshManager] [{Environment.CurrentManagedThreadId}] {message}");
	private static void LogTaskError(Task task)
	{
		if (task.IsFaulted)
			Service.Log.Error($"[NavmeshManager] Task failed with error: {task.Exception}");
	}

	public void Prune(IEnumerable<Vector3> points)
	{
		if (Navmesh == null || Query == null)
			throw new InvalidOperationException("can't prune, mesh is missing");

		var startPolys = points.Select(pt => Query.FindNearestMeshPoly(pt));
		Log($"seeding from start polys: {string.Join(", ", startPolys.Select(p => p.ToString("X")))}");
		var reachablePolys = Query.FindReachableMeshPolys([.. startPolys]);

		var pruneCount = 0;
		for (var i = 0; i < Navmesh.Mesh.GetMaxTiles(); i++)
		{
			var t = Navmesh.Mesh.GetTile(i);
			if (t.data?.header == null)
				continue;

			var prBase = Navmesh.Mesh.GetPolyRefBase(t);
			for (var j = 0; j < t.data.header.polyCount; j++)
			{
				var pref = prBase | (uint)j;
				if (Navmesh.Mesh.GetPolyFlags(pref, out var fl).Failed())
				{
					Log($"failed to fetch flags for {pref:X}");
					continue;
				}
				if (reachablePolys.Contains(pref))
				{
					if (Navmesh.Mesh.SetPolyFlags(pref, fl & ~Navmesh.FLAG_UNREACHABLE).Failed())
						Log($"failed to set flags for {pref:X}");
				}
				else
				{
					pruneCount++;
					if (Navmesh.Mesh.SetPolyFlags(pref, fl | Navmesh.FLAG_UNREACHABLE).Failed())
						Log($"failed to set flags for {pref:X}");
				}
			}
		}

		Log($"pruned {pruneCount} unreachable polygons");
	}
}
