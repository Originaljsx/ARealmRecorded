using System;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Hypostasis.Game.Structures;
using Dalamud.Bindings.ImGui;

namespace ARealmRecorded;

public static unsafe class PlaybackControlsUI
{
    public static readonly float[] presetSpeeds = [ 0.5f, 1, 2, 5, 10, 20 ];

    private static bool loadingPlayback = false;
    private static bool loadedPlayback = true;

    private static bool shouldPlaybackControlHide = false;
    private static bool showReplaySettings = false;
    private static bool showDebug = false;

    private static float lastSeek = 0;
    private static bool showUnstuckButton = false;
    private static readonly Stopwatch unstuckTimer = new();
    private static IFontHandle gameFont;

    public static void Initialize() => gameFont = DalamudApi.PluginInterface.UiBuilder.FontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamilyAndSize.Axis18));

    public static void Dispose() => gameFont?.Dispose();

    public static void Draw()
    {
        PlaybackWindow.Update();

        if (DalamudApi.GameGui.GameUiHidden || DalamudApi.Condition[ConditionFlag.WatchingCutscene]) return;

        if (!Common.ContentsReplayModule->InPlayback)
        {
            if (!loadingPlayback && !loadedPlayback) return;

            loadingPlayback = false;
            loadedPlayback = false;
            return;
        }

        if (DalamudApi.GameGui.GetAddonByName("TalkSubtitle") != nint.Zero) return; // Hide during cutscenes

        if (Common.ContentsReplayModule->seek != lastSeek || Common.ContentsReplayModule->IsPaused)
        {
            lastSeek = Common.ContentsReplayModule->seek;
            unstuckTimer.Restart();
            showUnstuckButton = false;
        }
        else if (unstuckTimer.ElapsedMilliseconds > 3_000)
        {
            showUnstuckButton = true;
            loadedPlayback = true;
        }

        if (!loadedPlayback)
        {
            if (Common.ContentsReplayModule->u0x720 != 0)
            {
                loadingPlayback = true;
            }
            else if (loadingPlayback && Common.ContentsReplayModule->u0x720 == 0)
            {
                loadedPlayback = true;
                if (!ARealmRecorded.Config.EnableWaymarks)
                    Game.ToggleWaymarks();
            }
            return;
        }

        ReplayHotbars.Draw();

        var addon = (AtkUnitBase*)DalamudApi.GameGui.GetAddonByName("ContentsReplayPlayer").Address;
        if (addon == null || (ARealmRecorded.Config.EnablePlaybackControlHiding && !addon->IsVisible && !showUnstuckButton))
        {
            shouldPlaybackControlHide = true;
            return;
        }

        DrawSkipButtons(addon);
        PlaybackWindow.DrawResizeGrip();

        // The buttons shrink and grow with the game's window
        var scale = ARealmRecorded.Config.PlaybackWindowScale;
        var style = ImGui.GetStyle();
        using var windowPadding = ImGuiEx.StyleVarBlock.Begin(ImGuiStyleVar.WindowPadding, style.WindowPadding * scale);
        using var framePadding = ImGuiEx.StyleVarBlock.Begin(ImGuiStyleVar.FramePadding, style.FramePadding * scale);
        using var itemSpacing = ImGuiEx.StyleVarBlock.Begin(ImGuiStyleVar.ItemSpacing, style.ItemSpacing * scale);
        using var itemInnerSpacing = ImGuiEx.StyleVarBlock.Begin(ImGuiStyleVar.ItemInnerSpacing, style.ItemInnerSpacing * scale);
        using var _ = ImGuiEx.StyleVarBlock.Begin(ImGuiStyleVar.Alpha, ARealmRecorded.Config.EnablePlaybackControlHiding && shouldPlaybackControlHide && !showUnstuckButton ? 0.001f : 1);
        var addonW = addon->RootNode->GetWidth() * addon->Scale;
        var addonPadding = addon->Scale * 8;
        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGui.SetNextWindowPos(new Vector2(addon->X + addonPadding, addon->Y + addonPadding) + ImGuiHelpers.MainViewport.Pos, ImGuiCond.Always, Vector2.UnitY);
        ImGui.SetNextWindowSize(new Vector2(addonW - addonPadding * 2, 0));
        ImGui.Begin("Expanded Playback", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings);
        ImGui.SetWindowFontScale(scale);

        if (showReplaySettings && !Common.ContentsReplayModule->IsLoadingChapter)
        {
            DrawReplaySettings();
            ImGui.Separator();
        }
        else if (showDebug)
        {
            DrawDebug();
            ImGui.Separator();
        }

        //if (ImGuiEx.FontButton(FontAwesomeIcon.List.ToIconString(), UiBuilder.IconFont))
        //    ReplayListUI.DisplayDetachedReplayList ^= true;
        //ImGuiEx.SetItemTooltip("Display replay list.");

        //ImGui.SameLine();
        if (ImGuiEx.FontButton(FontAwesomeIcon.Users.ToIconString(), UiBuilder.IconFont))
            Framework.Instance()->GetUIModule()->EnterGPose();
        ImGuiEx.SetItemTooltip("Enters group pose.");

        ImGui.SameLine();
        if (ImGuiEx.FontButton(FontAwesomeIcon.Video.ToIconString(), UiBuilder.IconFont))
            Framework.Instance()->GetUIModule()->EnterIdleCam(0, DalamudApi.TargetManager.FocusTarget is { } focus ? focus.GameObjectId : 0xE0000000);
        ImGuiEx.SetItemTooltip("Enters idle camera on the current focus target.");

        ImGui.SameLine();
        var v = Game.IsWaymarkVisible;
        if (ImGuiEx.FontButton(v ? FontAwesomeIcon.ToggleOn.ToIconString() : FontAwesomeIcon.ToggleOff.ToIconString(), UiBuilder.IconFont))
        {
            Game.ToggleWaymarks();
            ARealmRecorded.Config.EnableWaymarks ^= true;
            ARealmRecorded.Config.Save();
        }
        ImGuiEx.SetItemTooltip(v ? "Hide waymarks." : "Show waymarks.");

        using (ImGuiEx.FontBlock.Begin(UiBuilder.IconFont))
        {
            ImGui.SameLine();
            if (ImGui.Button(FontAwesomeIcon.Cog.ToIconString()))
                showReplaySettings ^= true;

            ImGui.SameLine();
            ImGui.Button(FontAwesomeIcon.Skull.ToIconString());
            if (ImGui.BeginPopupContextItem(ImU8String.Empty, ImGuiPopupFlags.MouseButtonLeft))
            {
                if (ImGui.Selectable(FontAwesomeIcon.DoorOpen.ToIconString()))
                    Common.ContentsReplayModule->overallDataOffset = long.MaxValue;
                ImGui.EndPopup();
            }

#if DEBUG
            ImGui.SameLine();
            if (ImGui.Button(FontAwesomeIcon.ExclamationTriangle.ToIconString()))
                showDebug ^= true;
#endif
        }

        if (showUnstuckButton)
        {
            ImGui.SameLine();
            var segment = Game.GetReplayDataSegmentDetour(Common.ContentsReplayModule);

            using (ImGuiEx.StyleColorBlock.Begin(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.TabActive)))
            {
                if (ImGui.Button("UNSTUCK") && segment != null)
                    Common.ContentsReplayModule->overallDataOffset += segment->Length;
            }
        }


        using (ImGuiEx.FontBlock.Begin(UiBuilder.IconFont))
        {
            var buttonSize = ImGui.CalcTextSize(FontAwesomeIcon.EyeSlash.ToIconString()) + ImGui.GetStyle().FramePadding * 2;
            ImGui.SameLine(ImGui.GetContentRegionMax().X - buttonSize.X);
            if (ImGui.Button(ARealmRecorded.Config.EnablePlaybackControlHiding ? FontAwesomeIcon.EyeSlash.ToIconString() : FontAwesomeIcon.Eye.ToIconString(), buttonSize))
            {
                ARealmRecorded.Config.EnablePlaybackControlHiding ^= true;
                ARealmRecorded.Config.Save();
            }
        }
        ImGuiEx.SetItemTooltip("Hides the menu under certain circumstances.");

        const int restartDelayMS = 12_000;
        var sliderWidth = ImGui.GetContentRegionAvail().X;
        var seekMS = Math.Max(Common.ContentsReplayModule->seek.ToMilliseconds(), (int)Common.ContentsReplayModule->chapters[0]->ms);
        var lastStartChapterMS = Common.ContentsReplayModule->chapters[Common.ContentsReplayModule->FindPreviousChapterType(2)]->ms;
        var nextStartChapterMS = Common.ContentsReplayModule->chapters[Common.ContentsReplayModule->FindNextChapterType(2)]->ms;
        if (lastStartChapterMS >= nextStartChapterMS)
            nextStartChapterMS = Common.ContentsReplayModule->replayHeader.totalMS;
        var currentTime = new TimeSpan(0, 0, 0, 0, (int)(seekMS - lastStartChapterMS));

        using (ImGuiEx.ItemWidthBlock.Begin(sliderWidth))
        {
            using (ImGuiEx.DisabledBlock.Begin(Common.ContentsReplayModule->IsLoadingChapter))
            using (ImGuiEx.StyleVarBlock.Begin(ImGuiStyleVar.GrabMinSize, 4))
                ImGui.SliderInt($"##Time{lastStartChapterMS}", ref seekMS, (int)lastStartChapterMS, (int)nextStartChapterMS - restartDelayMS, currentTime.ToString("hh':'mm':'ss"), ImGuiSliderFlags.NoInput);

            if (ImGui.IsItemHovered())
            {
                var hoveredWidth = ImGui.GetMousePos().X - ImGui.GetItemRectMin().X;
                var hoveredPercent = hoveredWidth / sliderWidth;
                if (hoveredPercent is >= 0.0f and <= 1.0f)
                {
                    var hoveredTime = new TimeSpan(0, 0, 0, 0, (int)Math.Min(Math.Max((int)((nextStartChapterMS - lastStartChapterMS - restartDelayMS) * hoveredPercent), 0), nextStartChapterMS - lastStartChapterMS));
                    ImGui.SetTooltip(hoveredTime.ToString("hh':'mm':'ss") + (Game.IsCrystallineConflict(Common.ContentsReplayModule->replayHeader.contentID) ? "\nShift + click to reload the arena if something looks wrong" : string.Empty));
                    if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                        ReplayManager.SeekToTime((uint)hoveredTime.TotalMilliseconds + lastStartChapterMS, ImGui.GetIO().KeyShift);
                    else if (ARealmRecorded.Config.EnableJumpToTime && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                        ReplayManager.JumpToTime((uint)hoveredTime.TotalMilliseconds + lastStartChapterMS);
                }
            }

            var speed = Common.ContentsReplayModule->speed;
            if (ImGui.SliderFloat("##Speed", ref speed, 0.05f, 10.0f, "%.2fx", ImGuiSliderFlags.AlwaysClamp))
                Common.ContentsReplayModule->speed = speed;
        }

        for (int i = 0; i < presetSpeeds.Length; i++)
        {
            if (i != 0)
                ImGui.SameLine();

            var s = presetSpeeds[i];
            if (ImGui.Button($"{s}x"))
                Common.ContentsReplayModule->speed = s == Common.ContentsReplayModule->speed ? 1 : s;
        }

        var customSpeed = ARealmRecorded.Config.CustomSpeedPreset;
        ImGui.SameLine();
        ImGui.Dummy(Vector2.Zero);
        ImGui.SameLine();
        if (ImGui.Button($"{customSpeed}x"))
            Common.ContentsReplayModule->speed = customSpeed == Common.ContentsReplayModule->speed ? 1 : customSpeed;

        PlaybackWindow.UpdatePanelDrag();

        shouldPlaybackControlHide = !ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.RectOnly);

        ImGui.End();
    }

    // Drawn on top of the game's window, in the gaps beside the play button
    private static void DrawSkipButtons(AtkUnitBase* addon)
    {
        const uint playButtonID = 14;
        if (!addon->IsReady || !addon->IsVisible) return;

        var play = addon->GetNodeById(playButtonID);
        if (play == null || !play->IsVisible()) return;

        // The window's texture also has the game's fast forward button
        const int playPartID = 10;
        var image = (AtkImageNode*)((AtkComponentNode*)play)->Component->UldManager.SearchNodeById(2);
        if (image == null || image->PartsList == null || image->PartsList->PartCount <= playPartID) return;
        var asset = image->PartsList->Parts[playPartID].UldAsset;
        if (asset == null || !asset->AtkTexture.IsTextureReady()) return;
        var texture = asset->AtkTexture.GetKernelTexture();
        if (texture == null || texture->D3D11ShaderResourceView == null) return;

        var scale = addon->Scale;
        var center = new Vector2(play->ScreenX, play->ScreenY) + new Vector2(play->GetWidth(), play->GetHeight()) * scale / 2 + ImGuiHelpers.MainViewport.Pos;
        var offset = new Vector2(29.25f * scale, 0);
        var handle = new ImTextureID(texture->D3D11ShaderResourceView);
        DrawSkipButton("Back", "Go back 5 seconds.", -5_000, center - offset, scale, handle);
        DrawSkipButton("Forward", "Skip 5 seconds.", 5_000, center + offset, scale, handle);
    }

    private static void DrawSkipButton(string name, string tooltip, int ms, Vector2 center, float scale, ImTextureID texture)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        var size = new Vector2(24, 36) * scale;
        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGui.SetNextWindowPos(center - new Vector2(12) * scale);
        ImGui.SetNextWindowSize(size);
        ImGui.Begin($"##Skip{name}", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav);
        if (ImGui.InvisibleButton(name, size))
            ReplayManager.Skip(ms);
        var isHovered = ImGui.IsItemHovered();
        ImGuiEx.SetItemTooltip(tooltip);

        var drawList = ImGui.GetWindowDrawList();
        drawList.PushClipRectFullScreen();

        // Smaller than the other round buttons, there isn't enough space beside the play button
        var textureSize = new Vector2(220, 304);
        var partSize = new Vector2(44);
        var part = new Vector2(isHovered ? 44 : 0, 212);
        var uv0 = part / textureSize;
        var uv1 = (part + partSize) / textureSize;
        if (ms < 0)
            (uv0.X, uv1.X) = (uv1.X, uv0.X);
        var halfSize = partSize * 0.8f * scale / 2;
        for (var i = 0; i < (isHovered ? 2 : 1); i++) // The game's buttons glow more while hovered
            drawList.AddImage(texture, center - halfSize, center + halfSize, uv0, uv1);

        DrawGameText(drawList, "5", center + new Vector2(0, 11 * scale), 12 * scale, scale);

        drawList.PopClipRect();
        ImGui.End();
        ImGui.PopStyleVar(3);
    }

    // White with a blue glow like the game's own text, the position is on its top edge
    public static void DrawGameText(ImDrawListPtr drawList, string text, Vector2 pos, float fontSize, float scale)
    {
        if (!gameFont.Available) return;

        using var _ = gameFont.Push();
        var font = ImGui.GetFont();
        var textSize = ImGui.CalcTextSize(text) * (fontSize / ImGui.GetFontSize());
        var textPos = pos - new Vector2(textSize.X / 2, 0);
        for (var i = 0; i < 8; i++)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.Tau / 8);
            drawList.AddText(font, fontSize, textPos + new Vector2(sin, cos) * scale, 0x50E08C00, text);
        }
        drawList.AddText(font, fontSize, textPos, 0xFFFFFFFF, text);
    }

    private static void DrawReplaySettings()
    {
        var save = false;

        if (ImGui.Checkbox("Hide Own Name (Requires Replay Restart)", ref ARealmRecorded.Config.EnableHideOwnName))
        {
            Game.replaceLocalPlayerNamePatch.Toggle();
            save = true;
        }

        save |= ImGui.Checkbox("Enable Quick Chapter Load", ref ARealmRecorded.Config.EnableQuickLoad);

        save |= ImGui.Checkbox("Enable Right Click to Jump to Time", ref ARealmRecorded.Config.EnableJumpToTime);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Doing this WILL result in playback not appearing correctly!");
        ImGui.SameLine();
        using (ImGuiEx.FontBlock.Begin(UiBuilder.IconFont))
            ImGui.TextColored(new Vector4(1, 1, 0, 1), FontAwesomeIcon.ExclamationTriangle.ToIconString());

        if (ImGui.Checkbox("Show Real Names on Nameplates (Crystalline Conflict)", ref ARealmRecorded.Config.EnableRealNames))
        {
            DalamudApi.NamePlateGui.RequestRedraw();
            save = true;
        }

        save |= ImGui.Checkbox("Show Hotbars (Crystalline Conflict)", ref ARealmRecorded.Config.EnableHotbars);
        save |= ImGui.Checkbox("Show Recent Abilities (Crystalline Conflict)", ref ARealmRecorded.Config.EnableRecentAbilities);

        save |= ImGui.SliderFloat("Loading Speed", ref ARealmRecorded.Config.MaxSeekDelta, 100, 2000, "%.f%%");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Can cause issues with some fights that contain arena changes.");

        save |= ImGui.SliderFloat("Speed Preset", ref ARealmRecorded.Config.CustomSpeedPreset, 0.05f, 60, "%.2fx", ImGuiSliderFlags.AlwaysClamp);

        if (save)
            ARealmRecorded.Config.Save();
    }

    [Conditional("DEBUG")]
    private static void DrawDebug()
    {
        var segment = Game.GetReplayDataSegmentDetour(Common.ContentsReplayModule);
        if (segment == null) return;

        ImGui.TextUnformatted($"Offset: {Common.ContentsReplayModule->overallDataOffset + sizeof(FFXIVReplay.Header) + sizeof(FFXIVReplay.ChapterArray):X}");
        ImGui.TextUnformatted($"Opcode: {segment->opcode:X}");
        ImGui.TextUnformatted($"Data Length: {segment->dataLength}");
        ImGui.TextUnformatted($"Time: {segment->ms / 1000f}");
        ImGui.TextUnformatted($"Object ID: {segment->objectID:X}");
    }
}