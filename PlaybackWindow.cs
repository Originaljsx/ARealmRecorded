using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Hypostasis.Game.Structures;

namespace ARealmRecorded;

// Makes the game's playback window movable
public static unsafe class PlaybackWindow
{
    private const byte lockedFlag = 0x40; // Stops the window from being dragged

    private static AtkUnitBase* placedAddon;
    private static bool wasLocked = false;
    private static bool isDraggingPanel = false;
    private static bool isDraggingWindow = false;
    private static Vector2 dragOffset;
    private static Vector2 windowDragStart;

    private static AtkUnitBase* Addon => (AtkUnitBase*)DalamudApi.GameGui.GetAddonByName("ContentsReplayPlayer").Address;

    public static void Update()
    {
        var addon = Common.ContentsReplayModule->InPlayback ? Addon : null;
        if (addon == null)
        {
            placedAddon = null;
            isDraggingPanel = false;
            isDraggingWindow = false;
            return;
        }

        if (!addon->IsReady || !addon->IsVisible) return;

        if (placedAddon != addon)
        {
            placedAddon = addon;
            wasLocked = (addon->Flags1A3 & lockedFlag) != 0;
            if (ARealmRecorded.Config.PlaybackWindowX >= 0)
                Move(addon, new Vector2(ARealmRecorded.Config.PlaybackWindowX, ARealmRecorded.Config.PlaybackWindowY), 0);
        }

        addon->Flags1A3 &= unchecked((byte)~lockedFlag);
        UpdateWindowDrag(addon);
    }

    // Call inside of the ImGui window, dragging its empty space moves both windows
    public static void UpdatePanelDrag()
    {
        var addon = placedAddon;
        if (addon == null) return;

        if (isDraggingPanel)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                Move(addon, ImGui.GetMousePos() + dragOffset, ImGui.GetWindowHeight());
                return;
            }

            isDraggingPanel = false;
            SavePosition(addon);
            return;
        }

        // Disabled controls don't count as hovered, so don't start dragging from them
        if (Common.ContentsReplayModule->IsLoadingChapter || !ImGui.IsWindowHovered() || ImGui.IsAnyItemHovered() || !ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return;

        isDraggingPanel = true;
        dragOffset = new Vector2(addon->X, addon->Y) - ImGui.GetMousePos();
    }

    // The game does the dragging here, this only remembers where it ended up
    private static void UpdateWindowDrag(AtkUnitBase* addon)
    {
        if (isDraggingPanel) return;

        var input = UIInputData.Instance();
        if (input != null && input->CursorInputs.MouseButtonHeldFlags.HasFlag(FFXIVClientStructs.FFXIV.Client.System.Input.MouseButtonFlags.LBUTTON))
        {
            if (!isDraggingWindow)
                windowDragStart = new Vector2(addon->X, addon->Y);
            isDraggingWindow = true;
            return;
        }

        if (!isDraggingWindow) return;
        isDraggingWindow = false;
        if (windowDragStart != new Vector2(addon->X, addon->Y))
            SavePosition(addon);
    }

    private static void Move(AtkUnitBase* addon, Vector2 pos, float panelHeight)
    {
        var screen = ImGuiHelpers.MainViewport.Size;
        var maxX = MathF.Max(screen.X - addon->RootNode->GetWidth() * addon->Scale, 0);
        var maxY = MathF.Max(screen.Y - addon->RootNode->GetHeight() * addon->Scale, 0);
        var minY = Math.Clamp(panelHeight - addon->Scale * 8, 0, maxY);
        addon->SetPosition((short)Math.Clamp(pos.X, 0, maxX), (short)Math.Clamp(pos.Y, minY, maxY));
    }

    private static void SavePosition(AtkUnitBase* addon)
    {
        var x = Math.Max((int)addon->X, 0);
        var y = Math.Max((int)addon->Y, 0);
        if (ARealmRecorded.Config.PlaybackWindowX == x && ARealmRecorded.Config.PlaybackWindowY == y) return;
        ARealmRecorded.Config.PlaybackWindowX = x;
        ARealmRecorded.Config.PlaybackWindowY = y;
        ARealmRecorded.Config.Save();
    }

    public static void Dispose()
    {
        var addon = Addon;
        if (addon == null || addon != placedAddon) return;
        if (wasLocked)
            addon->Flags1A3 |= lockedFlag;
        placedAddon = null;
    }
}
