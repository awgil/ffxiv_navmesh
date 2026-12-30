using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Dalamud.Plugin;

namespace Navmesh;

// Dalamud has no public API for custom repositories or for installing plugins, so this uses reflection.
// Based on PluginConfigComponent in https://github.com/PunishXIV/Questionable and DalamudReflector in ECommons.
// Any method here can throw if Dalamud's internals change.
internal static class DalamudRepoInstaller
{
    private const string PunishRepoUrl = "https://love.puni.sh/ment.json";

    // love.puni.sh/ment.json redirects to the second one, users can have either
    private static readonly string[] PunishRepoUrls = [PunishRepoUrl, "https://puni.sh/api/plugins"];

    // adds the repository if it's missing, or enables it if it's turned off
    private static void EnsurePunishRepo()
    {
        var repos = (IList)Get(GetConfig(), "ThirdRepoList")!;
        var matching = repos.Cast<object>().Where(r => IsPunishRepo(Get(r, "Url"))).ToList();
        if (matching.Any(r => Get(r, "IsEnabled") is true))
            return;

        var entry = matching.FirstOrDefault();
        if (entry == null)
        {
            entry = Activator.CreateInstance(DalamudType("Dalamud.Configuration.ThirdPartyRepoSettings"))!;
            Set(entry, "Url", PunishRepoUrl);
            repos.Add(entry);
        }
        Set(entry, "IsEnabled", true);
        Call(GetConfig(), "QueueSave");
    }

    // call from the draw thread: the config is modified before the first await
    public static async Task InstallFromPunishRepo(string internalName)
    {
        EnsurePunishRepo();

        var manager = GetService("Dalamud.Plugin.Internal.PluginManager");
        var manifest = FindManifest(manager, internalName);
        // if a refresh was already running, the first call only waits for that one, which may not include the new repository
        for (var i = 0; i < 2 && manifest == null; i++)
        {
            await (Task)Call(manager, "SetPluginReposFromConfigAsync", true)!;
            manifest = FindManifest(manager, internalName);
        }
        if (manifest == null)
            throw new InvalidOperationException($"{internalName} was not found in {PunishRepoUrl}");

        await (Task)Call(manager, "InstallPluginAsync", manifest, false, PluginLoadReason.Installer)!;
    }

    private static object? FindManifest(object manager, string internalName)
        => ((IEnumerable)Get(manager, "AvailablePlugins")!).Cast<object>().FirstOrDefault(m =>
            Get(m, "InternalName") is string name && name == internalName
            && Get(m, "SourceRepo") is { } repo && IsPunishRepo(Get(repo, "PluginMasterUrl")));

    private static bool IsPunishRepo(object? url)
        => url is string s && PunishRepoUrls.Contains(s.Split('?')[0].Trim().TrimEnd('/'), StringComparer.OrdinalIgnoreCase);

    private static object GetConfig() => GetService("Dalamud.Configuration.Internal.DalamudConfiguration");

    private static Type DalamudType(string name) => typeof(IDalamudPluginInterface).Assembly.GetType(name, true)!;

    private static object GetService(string name)
        => DalamudType("Dalamud.Service`1").MakeGenericType(DalamudType(name)).GetMethod("Get")!.Invoke(null, null)!;

    private static PropertyInfo Property(object obj, string name)
        => obj.GetType().GetProperty(name) ?? throw new MissingMemberException(obj.GetType().FullName, name);

    private static object? Get(object obj, string name) => Property(obj, name).GetValue(obj);
    private static void Set(object obj, string name, object? value) => Property(obj, name).SetValue(obj, value);

    private static object? Call(object obj, string name, params object?[] args)
    {
        var method = obj.GetType().GetMethod(name) ?? throw new MissingMethodException(obj.GetType().FullName, name);
        // some Dalamud versions have extra optional parameters
        var extra = method.GetParameters().Skip(args.Length).Select(p => p.HasDefaultValue ? p.DefaultValue : null);
        return method.Invoke(obj, [.. args, .. extra]);
    }
}
