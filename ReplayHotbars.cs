using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Config;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Hypostasis.Game.Structures;
using Lumina.Excel.Sheets;
using HotbarSlot = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlot;
using ActionManager = FFXIVClientStructs.FFXIV.Client.Game.ActionManager;
using HotbarSlotType = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlotType;

namespace ARealmRecorded;

// Draws the recording player's saved PvP hotbars where they are in the HUD layout.
// It is only a picture: there is nothing to click, and the game's hotbars and cooldowns are never changed
public static unsafe class ReplayHotbars
{
    private const int barCount = 18; // 10 hotbars and 8 cross hotbars
    private const int hotbarCount = 10;
    private const int slotCount = 16; // Hotbars only use 12

    // Sizes and positions from the game's hotbar windows (ActionBarCustom, ActionCross and ActionDoubleCross)
    private const float iconSize = 44;
    private static readonly (int columns, Vector2 size, Vector2 firstIcon, Vector2 spacing)[] hotbarShapes =
    [
        (12, new(624, 72), new(48, 14), new(45, 0)),
        (6, new(331, 121), new(48, 14), new(45, 49)),
        (4, new(241, 170), new(48, 14), new(45, 49)),
        (3, new(162, 260), new(14, 14), new(45, 49)),
        (2, new(117, 358), new(14, 14), new(45, 49)),
        (1, new(72, 618), new(14, 28), new(0, 45))
    ];
    private static readonly Vector2[] crossIcons = [ new(0, 29), new(42, 5), new(84, 29), new(42, 53) ]; // Left, up, right, down
    private static readonly float[] crossGroups = [ 18, 156, 302, 440 ];

    // Packets are found by size and content because opcodes change every patch
    private const ushort playerSpawnLength = 664;
    private const int playerSpawnJob = 151;
    private const ushort castLength = 32;
    private const ushort selfUpdateLength = 40;
    private const ushort directorUpdateCategory = 109;
    private const ushort limitGaugeCategory = 505;

    private const byte globalCooldownGroup = 58;
    private const int globalCooldownMS = 2_500;
    private const uint limitBreakCategory = 15;
    private const uint limitBreakGeneralAction = 3;
    private const uint sprintGeneralAction = 4;
    private const uint sprintAction = 29057;
    private static readonly uint[] commonActions = [ 29711, 29056, 29054, sprintAction ]; // Recuperate, Purify, Guard, Sprint

    private record struct Use(uint MS, long ReadyMS, int RecastMS, int Charges);

    private static readonly Dictionary<byte, List<Use>> cooldowns = [];
    private static readonly List<(uint ms, uint action)> actions = [];
    private static readonly List<(uint ms, uint value, uint max)> limitGauge = [];
    private static uint recorderJob;
    private static HotbarSlot* slots; // Copies of the saved slots
    private static readonly int[] filledSlots = new int[barCount];
    private static readonly List<(uint route, uint action)> jobActions = []; // Shown when there is no hotbar to show
    private static string lastStatus;

    public static void Load(FFXIVReplay* replay)
    {
        Clear();

        var recorder = FindRecorder(replay);
        if (recorder == 0)
        {
            DalamudApi.LogInfo("Replay hotbars: not available, the recording player was not found");
            return;
        }

        var sheet = DalamudApi.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        var casts = new Dictionary<uint, uint>();

        FFXIVReplay.DataSegment* segment;
        for (var offset = 0u; (segment = replay->GetDataSegment(offset)) != null; offset += segment->Length)
        {
            if (segment->objectID != recorder) continue;

            var data = segment->Data;
            switch (segment->dataLength)
            {
                case playerSpawnLength:
                    recorderJob = data[playerSpawnJob];
                    break;
                case selfUpdateLength when *(ushort*)data == limitGaugeCategory && *(uint*)(data + 12) > 0:
                    limitGauge.Add((segment->ms, *(uint*)(data + 8), *(uint*)(data + 12)));
                    break;
                case castLength when data[2] == 1 && *(ushort*)data == *(uint*)(data + 4) && *(float*)(data + 8) is > 0 and <= 10:
                    casts[*(uint*)(data + 4)] = segment->ms;
                    break;
                case 120 or 632 or 1208 or 1784 or 2360: // Depends on the number of targets
                    var id = *(uint*)(data + 8);
                    if (*(ushort*)(data + 28) != id || data[30] != 0 || data[31] != 1) break; // Sent again when it hits, only the first one counts
                    if (sheet.GetRowOrDefault(id) is not { IsPvP: true } action) break;

                    // Cooldowns start with the cast
                    var ms = segment->ms;
                    if (casts.Remove(id, out var castMS) && action.Cast100ms > 0 && ms - castMS < 10_000)
                        ms = castMS;

                    actions.Add((segment->ms, id));
                    AddUse(action, ms);
                    break;
            }
        }

        LoadJobActions();
        DalamudApi.LogInfo($"Replay hotbars: recording player found, job {recorderJob}, {actions.Count} actions used, {limitGauge.Count} limit gauge updates, {jobActions.Count} job actions");
    }

    private static void LoadJobActions()
    {
        foreach (var route in DalamudApi.DataManager.GetExcelSheet<ActionComboRoute>())
        {
            if (route.Action[0].ValueNullable is { IsPvP: true } first && first.ClassJob.RowId == recorderJob)
                jobActions.Add((route.RowId, first.RowId));
        }

        foreach (var action in DalamudApi.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>())
        {
            if (!action.IsPvP || !action.IsPlayerAction || action.ClassJob.RowId != recorderJob || jobActions.Exists(a => a.action == action.RowId)) continue;
            jobActions.Add((0, action.RowId));
        }

        foreach (var id in commonActions)
            jobActions.Add((0, id));
    }

    // Director updates are only sent to the recording player
    private static uint FindRecorder(FFXIVReplay* replay)
    {
        FFXIVReplay.DataSegment* segment;
        for (var offset = 0u; (segment = replay->GetDataSegment(offset)) != null; offset += segment->Length)
        {
            if (segment->dataLength == selfUpdateLength && *(ushort*)segment->Data == directorUpdateCategory)
                return segment->objectID;
        }
        return 0;
    }

    private static void AddUse(Lumina.Excel.Sheets.Action action, uint ms)
    {
        if (action.CooldownGroup is not 0 and not globalCooldownGroup)
            AddUse(action.CooldownGroup, ms, action.Recast100ms * 100, Math.Max((int)action.MaxCharges, 1));

        if (action.CooldownGroup == globalCooldownGroup)
            AddUse(globalCooldownGroup, ms, action.Recast100ms * 100, 1);
        else if (action.AdditionalCooldownGroup == globalCooldownGroup)
            AddUse(globalCooldownGroup, ms, globalCooldownMS, 1);
    }

    private static void AddUse(byte group, uint ms, int recastMS, int charges)
    {
        if (!cooldowns.TryGetValue(group, out var uses))
            cooldowns[group] = uses = [];

        var readyMS = (long)ms;
        if (uses.Count > 0)
        {
            // It was used, so a charge was ready. Packets can arrive late, and some effects shorten the global cooldown
            var last = uses[^1];
            readyMS = Math.Min(last.ReadyMS, ms + (long)(charges - 1) * recastMS);
            uses[^1] = last with { ReadyMS = readyMS };
        }

        uses.Add(new Use(ms, Math.Max(readyMS, ms) + recastMS, recastMS, charges));
    }

    private static bool TryGetCooldown(byte group, uint ms, out float remaining, out float recast, out int charges)
    {
        remaining = recast = charges = 0;
        if (!cooldowns.TryGetValue(group, out var uses)) return false;

        var i = uses.FindLastIndex(use => use.MS <= ms);
        if (i < 0 || uses[i].ReadyMS <= ms) return false;

        // The time left is for all charges, show the next one
        var use = uses[i];
        var remainingMS = use.ReadyMS - ms;
        var missing = (int)((remainingMS + use.RecastMS - 1) / use.RecastMS);
        remaining = (remainingMS - (long)(missing - 1) * use.RecastMS) / 1000f;
        recast = use.RecastMS / 1000f;
        charges = Math.Max(use.Charges - missing, 0);
        return true;
    }

    private static void LoadSlots()
    {
        var uiModule = Common.UIModule;
        var module = uiModule->GetRaptureHotbarModule();
        if (!module->ModuleReady) return;

        var sheet = DalamudApi.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        slots = (HotbarSlot*)NativeMemory.AllocZeroed(barCount * slotCount, (nuint)sizeof(HotbarSlot));
        for (uint bar = 0; bar < barCount; bar++)
        {
            var isShared = (module->HotbarShareStateBitmask[(int)bar / 8] & 1 << (int)bar % 8) != 0;
            var group = module->GetPvPSavedHotbarIndexForClassJobId(isShared ? 0 : recorderJob, true);

            for (uint i = 0; i < slotCount; i++)
            {
                var slot = GetSlot(bar, i);
                slot->Initialize();
                if (group < 0 || group >= module->SavedHotbars.Length) continue;

                ref var saved = ref module->SavedHotbars[group].Hotbars[(int)bar].Slots[(int)i];
                if (saved.CommandType == HotbarSlotType.Empty) continue;

                // Jobs that weren't played in a long time can still have removed actions
                if (saved.CommandType == HotbarSlotType.Action && sheet.GetRowOrDefault(saved.CommandId) is not { IsPvP: true }) continue;

                slot->Set(uiModule, saved.CommandType, saved.CommandId);
                filledSlots[bar]++;
            }
        }
    }

    private static HotbarSlot* GetSlot(uint bar, uint slot) => slots + bar * slotCount + slot;

    private static void FreeSlots()
    {
        if (slots == null) return;
        for (uint i = 0; i < barCount * slotCount; i++)
            slots[i].PopUpHelp.Dtor();
        NativeMemory.Free(slots);
        slots = null;
        Array.Clear(filledSlots);
    }

    public static void Draw()
    {
        if (recorderJob == 0) return;

        if (!ARealmRecorded.Config.EnableHotbars)
        {
            LogStatus("turned off in the settings");
            return;
        }

        if (slots == null)
            LoadSlots();

        // Which hotbars are turned on, this is a different setting for mouse and gamepad mode
        DalamudApi.GameConfig.TryGet(UiControlOption.HotbarDisp, out uint shownBars);
        var isGamepad = DalamudApi.GameConfig.TryGet(UiConfigOption.PadMode, out uint padMode) && padMode != 0;

        var ms = (uint)Math.Max(Common.ContentsReplayModule->seek.ToMilliseconds(), 0);
        var drawList = ImGui.GetBackgroundDrawList(ImGuiHelpers.MainViewport);
        var status = new StringBuilder();
        var isAnyDrawn = false;

        if (slots != null)
        {
            for (var i = 0; i < hotbarCount; i++)
            {
                if ((shownBars & 1 << i) == 0) continue;

                var hasLayout = TryGetLayout(i == 0 ? "_ActionBar" : $"_ActionBar{i:00}", out var layout);
                status.Append($", hotbar {i + 1} ({filledSlots[i]} slots, {(hasLayout ? "HUD layout" : "default position")})");
                if (filledSlots[i] == 0) continue;

                DrawHotbar(drawList, i, hasLayout ? layout : null, ms);
                isAnyDrawn = true;
            }

            if (isGamepad)
                isAnyDrawn |= DrawCrossHotbars(drawList, status, ms);
        }

        if (!isAnyDrawn)
            DrawJobActions(ms);

        LogStatus($"{(isAnyDrawn ? "showing hotbars" : "showing a row of the job's actions, no hotbar to show")}, {(isGamepad ? "gamepad" : "mouse")} mode, turned on 0x{shownBars:X}, "
            + $"saved hotbars {(slots != null ? "loaded" : "not ready")}, player {(DalamudApi.ObjectTable.LocalPlayer != null ? "found" : "not found")}, game's hotbars {CountGameHotbars()}{status}");
    }

    private static void LogStatus(string status)
    {
        if (status == lastStatus) return;
        lastStatus = status;
        DalamudApi.LogInfo($"Replay hotbars: {status}");
    }

    private static string CountGameHotbars()
    {
        int found = 0, ready = 0, visible = 0;
        for (var i = 0; i <= hotbarCount; i++)
        {
            var addon = (AtkUnitBase*)DalamudApi.GameGui.GetAddonByName(i switch { 0 => "_ActionBar", hotbarCount => "_ActionCross", _ => $"_ActionBar{i:00}" }).Address;
            if (addon == null) continue;
            found++;
            if (addon->IsReady) ready++;
            if (addon->IsVisible) visible++;
        }
        return $"{found} found {ready} ready {visible} visible";
    }

    // Only reads the list, the game's own function adds hotbars that are missing from it
    private static bool TryGetLayout(string addonName, out AddonConfigEntry layout)
    {
        layout = default;
        var config = AddonConfig.Instance();
        if (config == null || !config->IsLoaded || config->ActiveDataSet == null) return false;

        var hash = ~Lumina.Misc.Crc32.Get($"{addonName}_a");
        foreach (var entry in config->ActiveDataSet->UsedAddonConfigEntries)
        {
            if (entry.Value == null || entry.Value->AddonNameHash != hash) continue;
            layout = *entry.Value;
            return layout.Scale > 0;
        }
        return false;
    }

    // The position is a percentage of the screen, for one of the window's 9 corners, edges and center
    private static Vector2 GetLayoutPosition(AddonConfigEntry layout, Vector2 size, out float scale)
    {
        scale = layout.Scale * AtkUnitBase.GetGlobalUIScale();
        var anchor = new Vector2(layout.ByteValue1 % 3, layout.ByteValue1 / 3) / 2;
        return ImGuiHelpers.MainViewport.Pos + ImGuiHelpers.MainViewport.Size * new Vector2(layout.X, layout.Y) / 100 - size * scale * anchor;
    }

    private static Vector2 GetDefaultPosition(Vector2 size, float bottom, out float scale)
    {
        scale = AtkUnitBase.GetGlobalUIScale();
        return ImGuiHelpers.MainViewport.Pos + ImGuiHelpers.MainViewport.Size * new Vector2(0.5f, 1) - new Vector2(size.X / 2, size.Y + bottom) * scale;
    }

    private static void DrawHotbar(ImDrawListPtr drawList, int bar, AddonConfigEntry? layout, uint ms)
    {
        var shape = hotbarShapes[layout is { } l ? Math.Clamp((int)(l.ElementFlags >> 8 & 0xFF) - 1, 0, hotbarShapes.Length - 1) : 0];
        float scale;
        var pos = layout != null ? GetLayoutPosition(layout.Value, shape.size, out scale) : GetDefaultPosition(shape.size, 20 + bar * 50, out scale);
        for (var i = 0; i < 12; i++)
            DrawSlot(drawList, GetSlot((uint)bar, (uint)i), pos + (shape.firstIcon + shape.spacing * new Vector2(i % shape.columns, i / shape.columns)) * scale, new Vector2(iconSize * scale), ms);
    }

    private static bool DrawCrossHotbars(ImDrawListPtr drawList, StringBuilder status, uint ms)
    {
        var bar = GetCrossHotbar();
        if (bar < 0)
        {
            status.Append(", no saved cross hotbar");
            return false;
        }

        var size = new Vector2(588, 210);
        var hasLayout = TryGetLayout("_ActionCross", out var layout);
        float scale;
        var pos = hasLayout ? GetLayoutPosition(layout, size, out scale) : GetDefaultPosition(size, 0, out scale);
        status.Append($", cross hotbar {bar - hotbarCount + 1} ({filledSlots[bar]} slots, {(hasLayout ? "HUD layout" : "default position")})");

        // The other display type has both D-pads on the left and all buttons on the right
        var isAlternate = DalamudApi.GameConfig.TryGet(UiConfigOption.HotbarCrossDisp, out uint displayType) && displayType != 0;
        for (var i = 0; i < 4; i++)
        {
            var group = isAlternate && i is 1 or 2 ? 3 - i : i;
            DrawCrossGroup(drawList, bar, i, pos + new Vector2(crossGroups[group], 79) * scale, scale, ms);
        }

        // Without its own position the double cross hotbar replaces the cross hotbar while it is used, which isn't recorded
        var isPvPSetting = DalamudApi.GameConfig.TryGet(UiConfigOption.HotbarCrossSetPvpModeActive, out uint pvpSettings) && pvpSettings != 0;
        if (DalamudApi.GameConfig.TryGet(isPvPSetting ? UiConfigOption.HotbarWXHBEnablePvP : UiConfigOption.HotbarWXHBEnable, out uint isEnabled) && isEnabled != 0
            && DalamudApi.GameConfig.TryGet(UiConfigOption.HotbarWXHBFreeLayout, out uint isSeparate) && isSeparate != 0)
        {
            DrawDoubleCrossHotbar(drawList, "_ActionDoubleCrossL", isPvPSetting ? UiConfigOption.HotbarWXHBSetLeftPvP : UiConfigOption.HotbarWXHBSetLeft, status, ms);
            DrawDoubleCrossHotbar(drawList, "_ActionDoubleCrossR", isPvPSetting ? UiConfigOption.HotbarWXHBSetRightPvP : UiConfigOption.HotbarWXHBSetRight, status, ms);
        }
        return true;
    }

    // Changing sets isn't recorded, so this is the last one used in PvP, or else the first one with something in it
    private static int GetCrossHotbar()
    {
        if (DalamudApi.GameConfig.TryGet(UiConfigOption.HotbarCrossActiveSetPvP, out uint set) && set < barCount - hotbarCount && filledSlots[hotbarCount + set] > 0)
            return hotbarCount + (int)set;
        return Array.FindIndex(filledSlots, hotbarCount, count => count > 0);
    }

    private static void DrawDoubleCrossHotbar(ImDrawListPtr drawList, string addonName, UiConfigOption option, StringBuilder status, uint ms)
    {
        // Each cross hotbar has a left and a right half
        if (!DalamudApi.GameConfig.TryGet(option, out uint half) || half >= (barCount - hotbarCount) * 2 || !TryGetLayout(addonName, out var layout)) return;

        var bar = hotbarCount + (int)half / 2;
        var firstGroup = (int)half % 2 * 2;
        var pos = GetLayoutPosition(layout, new Vector2(266, 140), out var scale) + new Vector2(0, 18) * scale;
        status.Append($", double cross hotbar {bar - hotbarCount + 1}{(firstGroup == 0 ? "L" : "R")}");
        DrawCrossGroup(drawList, bar, firstGroup, pos, scale, ms);
        DrawCrossGroup(drawList, bar, firstGroup + 1, pos + new Vector2(138, 0) * scale, scale, ms);
    }

    private static void DrawCrossGroup(ImDrawListPtr drawList, int bar, int group, Vector2 pos, float scale, uint ms)
    {
        for (var i = 0; i < crossIcons.Length; i++)
            DrawSlot(drawList, GetSlot((uint)bar, (uint)(group * crossIcons.Length + i)), pos + crossIcons[i] * scale, new Vector2(iconSize * scale), ms);
    }

    // Can be dragged, its position is saved with the other plugin windows
    private static void DrawJobActions(uint ms)
    {
        var size = new Vector2(iconSize * AtkUnitBase.GetGlobalUIScale());
        var spacing = size.X * 0.05f;
        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGui.SetNextWindowPos(GetDefaultPosition(Vector2.Zero, 100, out _), ImGuiCond.FirstUseEver, new Vector2(0.5f, 1));
        ImGui.Begin("Replay Hotbar", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav);
        var pos = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        for (var i = 0; i < jobActions.Count; i++)
        {
            var (route, id) = jobActions[i];
            var action = route != 0 ? GetComboAction(route, ms) : GetAdjustedAction(id);
            DrawIcon(drawList, HotbarSlotType.Action, action, 0, pos + new Vector2(i * (size.X + spacing), 0), size, ms);
        }
        ImGui.Dummy(new Vector2(jobActions.Count * (size.X + spacing), size.Y));
        ImGui.End();
    }

    // Some actions turn into another while the player has a status
    private static uint GetAdjustedAction(uint id) =>
        DalamudApi.ObjectTable.LocalPlayer != null ? ActionManager.Instance()->GetAdjustedActionId(id) : id;

    private static void DrawSlot(ImDrawListPtr drawList, HotbarSlot* slot, Vector2 pos, Vector2 size, uint ms)
    {
        if (slot->CommandType == HotbarSlotType.Empty) return;

        // What the slot looks like right now, this also finds the icons of macros and of actions that turn into another
        var type = slot->ApparentSlotType;
        var id = slot->ApparentActionId;
        ushort param;
        if (DalamudApi.ObjectTable.LocalPlayer != null)
            RaptureHotbarModule.GetSlotAppearance(&type, &id, &param, Common.UIModule->GetRaptureHotbarModule(), slot);

        if (slot->CommandType == HotbarSlotType.PvPCombo && GetComboAction(slot->CommandId, ms) is var comboAction and not 0)
        {
            type = HotbarSlotType.Action;
            id = comboAction;
        }

        DrawIcon(drawList, type, id, type != HotbarSlotType.Action ? slot->GetIconIdForSlot(type, id) : 0, pos, size, ms);
    }

    private static void DrawIcon(ImDrawListPtr drawList, HotbarSlotType type, uint id, int iconID, Vector2 pos, Vector2 size, uint ms)
    {
        var isLimitBreak = type == HotbarSlotType.GeneralAction && id == limitBreakGeneralAction;
        if (type == HotbarSlotType.GeneralAction && id == sprintGeneralAction)
        {
            type = HotbarSlotType.Action;
            id = sprintAction;
        }

        var action = type == HotbarSlotType.Action ? DalamudApi.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id) : null;
        if (iconID <= 0)
            iconID = action?.Icon ?? 0;
        if (iconID <= 0) return;

        // Slots can have an icon that isn't in the game's files, such as emotes
        if (!DalamudApi.TextureProvider.TryGetFromGameIcon(new GameIconLookup((uint)iconID), out var texture)) return;
        drawList.AddImageRounded(texture.GetWrapOrEmpty().Handle, pos, pos + size, Vector2.Zero, Vector2.One, 0xFFFFFFFF, size.X * 0.1f);

        if (action != null)
        {
            isLimitBreak = action.Value.ActionCategory.RowId == limitBreakCategory && action.Value.IsPlayerAction;
            if (!isLimitBreak)
                DrawCooldown(drawList, action.Value, pos, size, ms);
        }

        if (isLimitBreak)
            DrawLimitGauge(drawList, pos, size, ms);
    }

    private static void DrawCooldown(ImDrawListPtr drawList, Lumina.Excel.Sheets.Action action, Vector2 pos, Vector2 size, uint ms)
    {
        var charges = Math.Max((int)action.MaxCharges, 1);
        var isUsable = true;
        if (action.CooldownGroup is not 0 and not globalCooldownGroup && TryGetCooldown(action.CooldownGroup, ms, out var remaining, out var recast, out charges))
        {
            isUsable = charges > 0;
            DrawSweep(drawList, pos, size, remaining / recast, isUsable ? 0x50000000 : 0xB0000000);
            DrawText(drawList, MathF.Ceiling(remaining).ToString("0"), pos + size / 2, size.Y * 0.5f, 0.5f);
        }

        if (isUsable && (action.CooldownGroup == globalCooldownGroup || action.AdditionalCooldownGroup == globalCooldownGroup) && TryGetCooldown(globalCooldownGroup, ms, out remaining, out recast, out _))
            DrawSweep(drawList, pos, size, remaining / recast, 0x90000000);

        if (action.MaxCharges > 1)
            DrawText(drawList, charges.ToString(), pos + size * new Vector2(0.95f, 0.8f), size.Y * 0.4f, 1);
    }

    private static void DrawLimitGauge(ImDrawListPtr drawList, Vector2 pos, Vector2 size, uint ms)
    {
        var i = limitGauge.FindLastIndex(gauge => gauge.ms <= ms);
        var (_, value, max) = i >= 0 ? limitGauge[i] : (0, 0, 1);
        if (value >= max) return;

        DrawSweep(drawList, pos, size, 1 - (float)value / max, 0xB0000000);
        DrawText(drawList, $"{value * 100 / max}%", pos + size / 2, size.Y * 0.4f, 0.5f);
    }

    // The next action of a combo that is on a single button
    private static uint GetComboAction(uint route, uint ms)
    {
        const uint comboMS = 15_000;
        if (DalamudApi.DataManager.GetExcelSheet<ActionComboRoute>().GetRowOrDefault(route) is not { } row) return 0;

        for (var i = actions.FindLastIndex(use => use.ms <= ms); i >= 0 && ms - actions[i].ms < comboMS; i--)
        {
            for (var j = 0; j < row.Action.Count; j++)
            {
                if (row.Action[j].RowId != actions[i].action) continue;
                return j + 1 < row.Action.Count && row.Action[j + 1].RowId != 0 ? row.Action[j + 1].RowId : row.Action[0].RowId;
            }
        }

        return row.Action[0].RowId;
    }

    // Darkens the part of the icon that is still on cooldown, clockwise like the game
    private static void DrawSweep(ImDrawListPtr drawList, Vector2 pos, Vector2 size, float remaining, uint color)
    {
        const int segments = 48;
        var center = pos + size / 2;
        var radius = size.Length() / 2;
        var start = 1 - Math.Clamp(remaining, 0, 1);

        // Smooth edges would leave lines between the triangles
        var flags = drawList.Flags;
        drawList.Flags &= ~ImDrawListFlags.AntiAliasedFill;
        drawList.PushClipRect(pos, pos + size, true);
        for (var i = (int)(start * segments); i < segments; i++)
            drawList.AddTriangleFilled(center, GetPoint(Math.Max(start, (float)i / segments)), GetPoint((float)(i + 1) / segments), color);
        drawList.PopClipRect();
        drawList.Flags = flags;

        Vector2 GetPoint(float turn)
        {
            var (sin, cos) = MathF.SinCos(turn * MathF.Tau);
            return center + new Vector2(sin, -cos) * radius;
        }
    }

    private static void DrawText(ImDrawListPtr drawList, string text, Vector2 pos, float fontSize, float alignment)
    {
        var font = ImGui.GetFont();
        var textSize = ImGui.CalcTextSize(text) * (fontSize / ImGui.GetFontSize());
        pos -= textSize * new Vector2(alignment, 0.5f);
        foreach (var offset in (ReadOnlySpan<Vector2>)[ new(-1, 0), new(1, 0), new(0, -1), new(0, 1) ])
            drawList.AddText(font, fontSize, pos + offset, 0xFF000000, text);
        drawList.AddText(font, fontSize, pos, 0xFFFFFFFF, text);
    }

    // Loads the saved hotbars again the next time they are drawn
    public static void Clear()
    {
        FreeSlots();
        cooldowns.Clear();
        actions.Clear();
        limitGauge.Clear();
        jobActions.Clear();
        recorderJob = 0;
        lastStatus = null;
    }
}
