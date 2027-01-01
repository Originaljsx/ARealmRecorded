using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Hypostasis.Game.Structures;

namespace ARealmRecorded;

// Makes the game's playback window movable and resizable
public static unsafe class PlaybackWindow
{
    private const byte lockedFlag = 0x40; // Stops the window from being dragged
    private const uint fixedScaleFlags = 0x200800; // Stop the window from being scaled
    private const float minScale = 0.5f;
    private const float maxScale = 1.5f;

    private static AtkUnitBase* placedAddon;
    private static bool wasLocked = false;
    private static bool isDraggingPanel = false;
    private static bool isDraggingWindow = false;
    private static bool isResizing = false;
    private static float panelHeight;
    private static float oldScale;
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
            isResizing = false;
            return;
        }

        if (!addon->IsReady || !addon->IsVisible) return;

        if (placedAddon != addon)
        {
            placedAddon = addon;
            wasLocked = (addon->Flags1A3 & lockedFlag) != 0;
            oldScale = addon->Scale;
            SetScale(addon, ARealmRecorded.Config.PlaybackWindowScale);
            if (ARealmRecorded.Config.PlaybackWindowX >= 0)
                Move(addon, new Vector2(ARealmRecorded.Config.PlaybackWindowX, ARealmRecorded.Config.PlaybackWindowY), 0);
        }

        SetScale(addon, ARealmRecorded.Config.PlaybackWindowScale); // The game resets it when its UI size changes
        addon->Flags1A3 &= unchecked((byte)~lockedFlag);
        UpdateWindowDrag(addon);
    }

    // Call inside of the ImGui window, dragging its empty space moves both windows
    public static void UpdatePanelDrag()
    {
        var addon = placedAddon;
        if (addon == null) return;

        panelHeight = ImGui.GetWindowHeight();
        if (isDraggingPanel)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                Move(addon, ImGui.GetMousePos() + dragOffset, panelHeight);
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

    // The chat window's corner, upside down because that one is at the top
    public static void DrawResizeGrip()
    {
        var addon = placedAddon;
        if (addon == null || !addon->IsReady || !addon->IsVisible) return;

        var root = new Vector2(addon->RootNode->GetWidth(), addon->RootNode->GetHeight());
        var pos = new Vector2(addon->X, addon->Y);
        var corner = pos + root * addon->Scale;
        var size = new Vector2(28) * addon->Scale;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGui.SetNextWindowPos(corner - size + ImGuiHelpers.MainViewport.Pos);
        ImGui.SetNextWindowSize(size);
        ImGui.Begin("##Resize", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav);
        ImGui.InvisibleButton("Resize", size);
        var isHovered = ImGui.IsItemHovered() || isResizing;
        if (isHovered)
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNwse);

        var textureSize = new Vector2(156, 112);
        var part = new Vector2(isHovered ? 0 : 28, 28);
        var texture = DalamudApi.TextureProvider.GetFromGame("ui/uld/ChatLog_hr1.tex").GetWrapOrEmpty();
        var imagePos = ImGui.GetWindowPos();
        ImGui.GetWindowDrawList().AddImage(texture.Handle, imagePos, imagePos + size, (part + new Vector2(0, 28)) / textureSize, (part + new Vector2(28, 0)) / textureSize);

        if (ImGui.IsItemActivated())
        {
            isResizing = true;
            dragOffset = corner - ImGui.GetMousePos();
        }
        else if (isResizing && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            var newSize = (ImGui.GetMousePos() + dragOffset - pos) / root / AtkUnitBase.GetGlobalUIScale();
            ARealmRecorded.Config.PlaybackWindowScale = Math.Clamp((newSize.X + newSize.Y) / 2, minScale, maxScale);
            SetScale(addon, ARealmRecorded.Config.PlaybackWindowScale);
            Move(addon, pos, panelHeight);
        }
        else if (isResizing)
        {
            isResizing = false;
            SavePosition(addon);
            ARealmRecorded.Config.Save();
        }

        ImGui.End();
        ImGui.PopStyleVar(3);
    }

    // The game multiplies it with its own UI size
    private static void SetScale(AtkUnitBase* addon, float scale)
    {
        if (MathF.Abs(addon->Scale - scale * AtkUnitBase.GetGlobalUIScale()) < 0.001f) return;
        var flags = addon->Flags1C8;
        addon->Flags1C8 &= ~fixedScaleFlags;
        addon->SetScale(scale, true);
        addon->Flags1C8 = flags;
    }

    // The game does the dragging here, this only remembers where it ended up
    private static void UpdateWindowDrag(AtkUnitBase* addon)
    {
        if (isDraggingPanel || isResizing) return;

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
        SetScale(addon, oldScale / AtkUnitBase.GetGlobalUIScale());
        placedAddon = null;
    }
}
