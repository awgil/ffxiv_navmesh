using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;

namespace Navmesh;

public sealed class DeprecationWindow : Window, IDisposable
{
    private bool _haveMTR;
    private bool _shown;
    private Task? _install;
    private readonly IDalamudPluginInterface dalamud;

    public DeprecationWindow(IDalamudPluginInterface dalamud) : base("vnav is going away!", ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.dalamud = dalamud;
        _haveMTR = dalamud.InstalledPlugins.Any(p => p.InternalName == "MappingTheRealm");
        dalamud.ActivePluginsChanged += OnActivePluginsChanged;
    }

    public void Dispose()
    {
        dalamud.ActivePluginsChanged -= OnActivePluginsChanged;
    }

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        _haveMTR |= args.AffectedInternalNames.Contains("MappingTheRealm");
    }

    public override void PreDraw()
    {
        // only on the first frame after load, so the user can still move the window afterwards
        if (_shown)
            return;
        _shown = true;

        ImGui.SetNextWindowPos(ImGui.GetMainViewport().GetCenter(), ImGuiCond.Always, new Vector2(0.5f));
        ImGui.SetNextWindowFocus();
    }

    public override void Draw()
    {
        ImGui.Text("vnavmesh has been replaced by MappingTheRealm.");
        ImGui.Spacing();
        if (_haveMTR)
        {
            ImGui.Text("You can safely uninstall vnavmesh. The behavior of your other plugins won't change.");
            ImGui.Spacing();
            if (ImGui.Button("Open plugin installer"))
                dalamud.OpenPluginInstallerTo(Dalamud.Interface.PluginInstallerOpenKind.InstalledPlugins, "vnavmesh");
        }
        else
        {
            DrawInstall();
        }
    }

    private void DrawInstall()
    {
        var installing = _install is { IsCompleted: false };
        ImGui.BeginDisabled(installing);
        if (ImGui.Button(installing ? "Installing..." : "Install MappingTheRealm"))
            _install = Install();
        ImGui.EndDisabled();

        if (_install is { IsFaulted: true })
            ImGui.TextWrapped("Couldn't install MappingTheRealm. Check /xllog for details.");
    }

    private async Task Install()
    {
        try
        {
            await DalamudRepoInstaller.InstallFromPunishRepo("MappingTheRealm");
            _haveMTR = true;
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "Failed to install MappingTheRealm");
            throw;
        }
    }
}
