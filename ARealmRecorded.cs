using System;
using System.Linq;
using Dalamud.Game.Gui.Toast;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin;

namespace ARealmRecorded;

public class ARealmRecorded(IDalamudPluginInterface pluginInterface) : DalamudPlugin<Configuration>(CheckOriginal(pluginInterface)), IDalamudPlugin
{
    public string Name => "A Realm Recorded PvP";

    // Both patch the same game code
    private static IDalamudPluginInterface CheckOriginal(IDalamudPluginInterface pluginInterface) =>
        pluginInterface.InstalledPlugins.Any(p => p.InternalName == "ARealmRecorded" && p.IsLoaded)
            ? throw new InvalidOperationException("Turn off the original A Realm Recorded first, the two can't run together.")
            : pluginInterface;

    protected override void Initialize()
    {
        Game.Initialize();
        ReplayPacketManager.Initialize();
        ReplayNames.Initialize();
        PlaybackControlsUI.Initialize();
        DalamudApi.ToastGui.Toast += OnToast;
    }

    protected override unsafe void ToggleConfig() => Common.UIModule->ExecuteMainCommand(76);

    [PluginCommand("/dutyrecorder", HelpMessage = "Opens the duty recorder.")]
    private void OnDutyRecorderCommand(string command, string argument) => ToggleConfig();

    protected override void Draw()
    {
        ReplayListUI.Draw();
        PlaybackControlsUI.Draw();
    }

    private static unsafe void OnToast(ref SeString message, ref ToastOptions options, ref bool isHandled)
    {
        if (isHandled || !Common.ContentsReplayModule->IsLoadingChapter && Common.ContentsReplayModule->speed < 5) return;
        isHandled = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;
        DalamudApi.ToastGui.Toast -= OnToast;
        PlaybackWindow.Dispose();
        PlaybackControlsUI.Dispose();
        ReplayNames.Dispose();
        Game.Dispose();
    }
}