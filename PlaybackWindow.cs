using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Hypostasis.Game.Structures;

namespace ARealmRecorded;

// Makes the game's playback window movable and removes its chapter controls
public static unsafe class PlaybackWindow
{
    private const uint chapterControlsID = 2; // Holds the 3 chapter controls and nothing else
    private const uint chapterListID = 3; // The buttons beside it are 4 (next) and 5 (previous)
    private const uint windowID = 21;
    private static readonly uint[] windowPartIDs = [ 1, 4, 6 ]; // The nodes inside of the window that are as tall as it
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
        SetChapterControls(addon, false);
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

    private static void SetChapterControls(AtkUnitBase* addon, bool show)
    {
        var controls = addon->GetNodeById(chapterControlsID);
        if (controls == null || controls->IsVisible() == show) return;

        // Leave the window alone if a patch changed it
        var list = GetComponent(addon->GetNodeById(chapterListID));
        var window = GetComponent(addon->GetNodeById(windowID));
        if (list == null || list->GetComponentType() != ComponentType.DropDownList || list->OwnerNode->AtkResNode.ParentNode != controls
            || window == null || window->GetComponentType() != ComponentType.Window) return;

        controls->ToggleVisibility(show);

        // The chapter controls are the bottom row, so the window can end above them
        var height = (short)(show ? controls->GetHeight() : -controls->GetHeight());
        AddHeight(addon->RootNode, height);
        AddHeight(addon->GetNodeById(windowID), height);
        foreach (var id in windowPartIDs)
            AddHeight(window->GetNodeById(id), height);

        if (!show)
            SkipChapterControls(addon);
        addon->UpdateCollisionNodeList(false);
    }

    // Gamepad navigation goes through the chapter controls, connect the rows above and below them instead
    private static void SkipChapterControls(AtkUnitBase* addon)
    {
        const byte play = 1, normalSpeed = 19, fastestSpeed = 21;

        for (uint id = 9; id < windowID; id++)
        {
            var component = GetComponent(addon->GetNodeById(id));
            if (component == null) continue;

            var info = &component->CursorNavigationInfo;
            if (info->Index == 0) continue;

            var target = info->Index is >= normalSpeed and <= fastestSpeed ? play : normalSpeed;
            if (IsChapterControl(info->UpIndex)) info->UpIndex = target;
            if (IsChapterControl(info->DownIndex)) info->DownIndex = target;
            if (IsChapterControl(info->LeftIndex)) info->LeftIndex = target;
            if (IsChapterControl(info->RightIndex)) info->RightIndex = target;
        }

        static bool IsChapterControl(byte index) => index is >= 10 and <= 12;
    }

    private static void AddHeight(AtkResNode* node, short height)
    {
        if (node != null)
            node->SetHeight((ushort)(node->GetHeight() + height));
    }

    private static AtkComponentBase* GetComponent(AtkResNode* node) =>
        node != null && (ushort)node->Type >= 1000 ? ((AtkComponentNode*)node)->Component : null;

    public static void Dispose()
    {
        var addon = Addon;
        if (addon == null || addon != placedAddon) return;
        SetChapterControls(addon, true);
        if (wasLocked)
            addon->Flags1A3 |= lockedFlag;
        placedAddon = null;
    }
}
