using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Config;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Hypostasis.Game.Structures;
using Lumina.Excel.Sheets;
using HotbarSlot = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlot;
using HotbarSlotType = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlotType;

namespace ARealmRecorded;

// Draws the recording player's saved PvP hotbars where they are in the HUD layout.
// Other players' hotbars aren't in the recording, so for them it's a row of their job's actions.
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
    private const float crossGroupsY = 79;
    private const float halfWidth = 266; // Half of a cross hotbar has two groups

    // Packets are found by size and content because opcodes change every patch
    private const ushort playerSpawnLength = 664;
    private const int playerSpawnJob = 151;
    private const ushort castLength = 32;
    private const ushort actorUpdateLength = 24;
    private const ushort lifeCategory = 2; // 1 is alive, 2 is dead
    private const ushort statusLostCategory = 21;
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

    private const uint comboMS = 15_000;

    // What makes a cooldown shorter besides time, from the action descriptions
    private const int reset = int.MaxValue;
    private static readonly (uint action, byte group, int cutMS)[] actionCuts =
    [
        (39189, 2, reset), (39189, 5, reset), // Rattling Coil: Uncoiled Fury, Snake Scales
        (29246, 2, 6_000), // Fall Malefic with Double Cast
        (29391, 3, 4_000), (29392, 3, 4_000) // Powerful Shot and Pitch Perfect: Harmonic Arrow
    ];
    // When a player dies that was hit with the action, or with any action if it's 0
    private static readonly (uint job, uint action, uint withinMS, byte group, int cutMS)[] deathCuts =
    [
        (32, 29092, 12_500, 2, reset), // Plunge
        (41, 0, 10_000, 8, 15_000) // Rattling Coil, for kills and assists. Assists aren't in the recording, the time is a guess
    ];
    private const uint temperaCoat = 39211;
    private const uint temperaGrassa = 39212;
    private const uint temperaCoatStatus = 4114;
    private const uint temperaCoatMS = 9_800; // It lasts 10 seconds, it was fully absorbed when it's lost before that
    private const byte temperaCoatGroup = 4;
    private const int temperaCoatCutMS = 5_000;
    private static readonly uint[] harmonicArrows = [ 41464, 41465, 41466, 41964 ]; // With 1 to 4 charges, it uses all of them

    // These are in the recording as actions, but nobody presses them
    private const ushort effectIcon = 405;
    private static readonly uint[] effectActions = [ 29131, 29498, 29559 ]; // Terminal Trigger and Sky Shatter when they end by themselves, Hollow Nozuchi

    // Actions that replace another, but are missing from the game's list of them
    private static readonly Dictionary<uint, uint> otherReplacements = new()
    {
        [29503] = 29500, [29510] = 29500, [29707] = 29500, [41452] = 29500, // Assassinate, Forked Raiju, Fleeting Raiju, Zesho Meppo
        [29650] = 29649, [29651] = 29649, [30896] = 29649, [41473] = 29649, // Fire
        [29654] = 29653, [29655] = 29653, [30897] = 29653, [41474] = 29653, // Blizzard
        [39169] = 39157, [39170] = 39157, [39171] = 39157, [39172] = 39157, // Generations
        [39187] = 39185, [39188] = 39185, // Backlash
        [39192] = 39191, [39193] = 39191, [39194] = 39191, [39195] = 39191, [39196] = 39191, // Fire in Red
        [39200] = 39204, [39201] = 39204, [39202] = 39204, [39203] = 39204 // Creature Motif
    };

    private const int litMS = 500; // How long a button is lit after it was used
    private const int recentMS = 6_000;
    private const int recentFadeMS = 1_000;
    private const int recentSlideMS = 200;
    private const int recentCount = 8;

    private record struct Use(uint MS, long ReadyMS, int RecastMS, int Charges);

    private class Button
    {
        public uint Route; // For combos on a single button
        public uint Action;
        public readonly List<(uint ms, uint action)> Uses = [];
    }

    private class Player
    {
        public uint Job;
        public readonly Dictionary<byte, List<Use>> Cooldowns = [];
        public readonly List<(uint ms, uint action)> Actions = [];
        public readonly Dictionary<uint, uint> Casts = [];
        public readonly Dictionary<(uint target, uint action), uint> Hits = [];
        public readonly List<Button> Buttons = []; // All actions of the job
    }

    private static readonly Dictionary<uint, Player> players = [];
    private static Player recorder;
    private static readonly List<(uint ms, uint value, uint max)> limitGauge = []; // Only recorded for the recording player
    private static readonly Dictionary<uint, List<(uint action, int type, uint param)>> replacements = [];
    private static readonly Dictionary<(uint route, uint action), uint> comboReplacements = []; // Actions that replace one step of a combo
    private static readonly HashSet<uint> statuses = []; // Of the player that is being drawn
    private static HotbarSlot* slots; // Copies of the saved slots
    private static readonly int[] filledSlots = new int[barCount];
    private static readonly List<(Vector2 min, Vector2 max)> usedAreas = []; // Where hotbars were drawn this frame
    private static string draggedWindow;
    private static bool isDragged;
    private static Vector2 dragOffset;
    private static string lastStatus;

    public static void Load(FFXIVReplay* replay)
    {
        Clear();

        LoadReplacements();
        var recorderID = FindRecorder(replay);
        var sheet = DalamudApi.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();

        FFXIVReplay.DataSegment* segment;
        for (var offset = 0u; (segment = replay->GetDataSegment(offset)) != null; offset += segment->Length)
        {
            if (segment->objectID >> 28 != 1) continue;

            var data = segment->Data;
            switch (segment->dataLength)
            {
                case playerSpawnLength:
                    GetPlayer(segment->objectID).Job = data[playerSpawnJob];
                    break;
                case selfUpdateLength when segment->objectID == recorderID && *(ushort*)data == limitGaugeCategory && *(uint*)(data + 12) > 0:
                    limitGauge.Add((segment->ms, *(uint*)(data + 8), *(uint*)(data + 12)));
                    break;
                case castLength when data[2] == 1 && *(ushort*)data == *(uint*)(data + 4) && *(float*)(data + 8) is > 0 and <= 10:
                    GetPlayer(segment->objectID).Casts[*(uint*)(data + 4)] = segment->ms;
                    break;
                case actorUpdateLength when *(ushort*)data == lifeCategory && *(uint*)(data + 4) == 1:
                    // All cooldowns are ready after a respawn
                    foreach (var group in GetPlayer(segment->objectID).Cooldowns.Keys)
                    {
                        if (group != globalCooldownGroup)
                            CutCooldown(GetPlayer(segment->objectID), group, segment->ms, reset);
                    }
                    break;
                case actorUpdateLength when *(ushort*)data == lifeCategory && *(uint*)(data + 4) == 2:
                    AddDeath(segment->objectID, segment->ms);
                    break;
                case actorUpdateLength when *(ushort*)data == statusLostCategory && *(uint*)(data + 4) == temperaCoatStatus:
                    var pictomancer = GetPlayer(segment->objectID);
                    var last = pictomancer.Actions.FindLastIndex(use => use.action == temperaCoat);
                    if (last >= 0 && segment->ms - pictomancer.Actions[last].ms < temperaCoatMS)
                        CutCooldown(pictomancer, temperaCoatGroup, segment->ms, temperaCoatCutMS);
                    break;
                case 120 or 632 or 1208 or 1784 or 2360: // Depends on the number of targets
                    var id = *(uint*)(data + 8);
                    if (*(ushort*)(data + 28) != id) break;

                    // The targets are after 64 bytes of effects for each of them
                    var player = GetPlayer(segment->objectID);
                    var targetCount = (segment->dataLength - 48) / 72;
                    for (var i = 0; i < targetCount; i++)
                        player.Hits[(*(uint*)(data + 48 + targetCount * 64 + i * 8), id)] = segment->ms;

                    if (data[30] != 0 || data[31] != 1) break; // Sent again when it hits, only the first one counts
                    if (sheet.GetRowOrDefault(id) is not { IsPvP: true } action) break;

                    // Cooldowns start with the cast
                    var ms = segment->ms;
                    if (player.Casts.Remove(id, out var castMS) && action.Cast100ms > 0 && ms - castMS < 10_000)
                        ms = castMS;

                    AddUse(player, action, ms);
                    foreach (var (cutAction, group, cutMS) in actionCuts)
                    {
                        if (cutAction == id)
                            CutCooldown(player, group, ms, cutMS);
                    }

                    // This also ends Tempera Coat, just before it in the recording, but that doesn't make the cooldown shorter
                    if (id == temperaGrassa && player.Cooldowns.TryGetValue(temperaCoatGroup, out var uses) && uses.Count > 1 && uses[^1].MS == ms)
                        uses.RemoveAt(uses.Count - 1);

                    if (action.Icon != effectIcon && Array.IndexOf(effectActions, id) < 0)
                        player.Actions.Add((segment->ms, id));
                    break;
            }
        }

        foreach (var player in players.Values)
            LoadButtons(player);

        if (players.TryGetValue(recorderID, out recorder) && recorder.Job == 0)
            recorder = null;

        DalamudApi.LogInfo($"Replay hotbars: {players.Count} players found, "
            + (recorder != null ? $"recording player's job {recorder.Job}, {recorder.Actions.Count} actions used, {limitGauge.Count} limit gauge updates, {recorder.Buttons.Count} job actions" : "the recording player was not found"));
    }

    private static Player GetPlayer(uint id)
    {
        if (!players.TryGetValue(id, out var player))
            players[id] = player = new Player();
        return player;
    }

    // Which actions turn into another, and when
    private static void LoadReplacements()
    {
        if (replacements.Count > 0) return;

        foreach (var rows in DalamudApi.DataManager.GetSubrowExcelSheet<ReplaceAction>())
        {
            foreach (var row in rows)
            {
                if (row.Action.ValueNullable is not { IsPvP: true }) continue;

                int[] types = [ row.Type1, row.Type2, row.Type3, row.Type4 ];
                uint[] parameters = [ row.Param1.RowId, row.Param2.RowId, row.Param3.RowId, row.Param4.RowId ];
                var list = replacements[row.Action.RowId] = [];
                for (var i = 0; i < types.Length; i++)
                {
                    if (row.ReplaceActions[i].RowId != 0)
                        list.Add((row.ReplaceActions[i].RowId, types[i], parameters[i]));
                }
            }
        }

        foreach (var route in DalamudApi.DataManager.GetExcelSheet<ActionComboRoute>())
        {
            var shared = new HashSet<uint>();
            foreach (var step in route.Action)
            {
                if (!replacements.TryGetValue(step.RowId, out var list)) continue;
                foreach (var (action, _, _) in list)
                {
                    if (!shared.Contains(action) && comboReplacements.TryAdd((route.RowId, action), step.RowId)) continue;
                    comboReplacements.Remove((route.RowId, action));
                    shared.Add(action);
                }
            }
        }
    }

    private static void LoadButtons(Player player)
    {
        if (player.Job == 0) return;

        var sheet = DalamudApi.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        var routes = DalamudApi.DataManager.GetExcelSheet<ActionComboRoute>();
        foreach (var route in routes)
        {
            if (route.Action[0].ValueNullable is { IsPvP: true } first && first.ClassJob.RowId == player.Job)
                player.Buttons.Add(new Button { Route = route.RowId, Action = first.RowId });
        }

        foreach (var action in sheet)
        {
            if (!action.IsPvP || !action.IsPlayerAction || action.ClassJob.RowId != player.Job || player.Buttons.Exists(button => button.Action == action.RowId)) continue;
            player.Buttons.Add(new Button { Action = action.RowId });
        }

        foreach (var id in commonActions)
            player.Buttons.Add(new Button { Action = id });

        var buttons = new Dictionary<uint, Button>();
        foreach (var use in player.Actions)
        {
            if (!buttons.TryGetValue(use.action, out var button))
                buttons[use.action] = button = FindButton(use.action);
            button?.Uses.Add(use);
        }

        Button FindButton(uint id)
        {
            var original = otherReplacements.GetValueOrDefault(id, id);
            var group = sheet.GetRow(id).CooldownGroup;
            return player.Buttons.Find(button => HasAction(button, action => action == original))
                ?? player.Buttons.Find(button => HasAction(button, action => replacements.TryGetValue(action, out var list) && list.Exists(replacement => replacement.action == id)))
                ?? player.Buttons.Find(button => group is not 0 and not globalCooldownGroup && sheet.GetRow(button.Action).CooldownGroup == group);
        }

        bool HasAction(Button button, Predicate<uint> predicate)
        {
            if (button.Route == 0) return predicate(button.Action);
            foreach (var step in routes.GetRow(button.Route).Action)
            {
                if (step.RowId != 0 && predicate(step.RowId)) return true;
            }
            return false;
        }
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

    private static void AddDeath(uint id, uint ms)
    {
        foreach (var (playerID, player) in players)
        {
            if (playerID == id) continue;
            foreach (var (job, action, withinMS, group, cutMS) in deathCuts)
            {
                if (player.Job != job) continue;
                foreach (var (hit, hitMS) in player.Hits)
                {
                    if (hit.target != id || action != 0 && hit.action != action || ms - hitMS > withinMS) continue;
                    CutCooldown(player, group, ms, cutMS);
                    break;
                }
            }
        }
    }

    private static void AddUse(Player player, Lumina.Excel.Sheets.Action action, uint ms)
    {
        if (action.CooldownGroup is not 0 and not globalCooldownGroup)
            AddUse(player, action.CooldownGroup, ms, action.Recast100ms * 100, Math.Max((int)action.MaxCharges, 1), Math.Max(Array.IndexOf(harmonicArrows, action.RowId) + 1, 1));

        if (action.CooldownGroup == globalCooldownGroup)
            AddUse(player, globalCooldownGroup, ms, action.Recast100ms * 100, 1);
        else if (action.AdditionalCooldownGroup == globalCooldownGroup)
            AddUse(player, globalCooldownGroup, ms, globalCooldownMS, 1);
    }

    private static void AddUse(Player player, byte group, uint ms, int recastMS, int charges, int usedCharges = 1)
    {
        if (!player.Cooldowns.TryGetValue(group, out var uses))
            player.Cooldowns[group] = uses = [];

        var readyMS = (long)ms;
        if (uses.Count > 0)
        {
            // It was used, so its charges were ready. Packets can arrive late, and some effects shorten the global cooldown
            var last = uses[^1];
            readyMS = Math.Min(last.ReadyMS, ms + (long)(charges - usedCharges) * recastMS);
            uses[^1] = last with { ReadyMS = readyMS };
        }

        uses.Add(new Use(ms, Math.Max(readyMS, ms) + (long)usedCharges * recastMS, recastMS, charges));
    }

    private static void CutCooldown(Player player, byte group, uint ms, int cutMS)
    {
        if (player.Cooldowns.TryGetValue(group, out var uses) && uses[^1] is var last && last.ReadyMS > ms)
            uses.Add(last with { MS = ms, ReadyMS = Math.Max(last.ReadyMS - cutMS, ms) });
    }

    private static bool TryGetCooldown(Player player, byte group, uint ms, out float remaining, out float recast, out int charges)
    {
        remaining = recast = charges = 0;
        if (!player.Cooldowns.TryGetValue(group, out var uses)) return false;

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
            var group = module->GetPvPSavedHotbarIndexForClassJobId(isShared ? 0 : recorder.Job, true);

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
        if (players.Count == 0) return;

        var ms = (uint)Math.Max(Common.ContentsReplayModule->seek.ToMilliseconds(), 0);
        var status = new StringBuilder();
        usedAreas.Clear();

        if (recorder == null)
            status.Append("the recording player was not found");
        else if (!ARealmRecorded.Config.EnableHotbars)
            status.Append("turned off in the settings");
        else
            DrawHotbars(status, ms);

        DrawAbilities(status, ms);
        LogStatus(status.ToString());
    }

    private static void DrawHotbars(StringBuilder status, uint ms)
    {
        if (slots == null)
            LoadSlots();

        // Which hotbars are turned on, this is a different setting for mouse and gamepad mode
        DalamudApi.GameConfig.TryGet(UiControlOption.HotbarDisp, out uint shownBars);
        var isGamepad = DalamudApi.GameConfig.TryGet(UiConfigOption.PadMode, out uint padMode) && padMode != 0;

        var drawList = ImGui.GetBackgroundDrawList(ImGuiHelpers.MainViewport);
        var bars = new StringBuilder();
        var isAnyDrawn = false;
        ReadStatuses(DalamudApi.ObjectTable.LocalPlayer);

        if (slots != null)
        {
            for (var i = 0; i < hotbarCount; i++)
            {
                if ((shownBars & 1 << i) == 0) continue;

                var hasLayout = TryGetLayout(i == 0 ? "_ActionBar" : $"_ActionBar{i:00}", out var layout);
                bars.Append($", hotbar {i + 1} ({filledSlots[i]} slots, {(hasLayout ? "HUD layout" : "default position")})");
                if (filledSlots[i] == 0) continue;

                DrawHotbar(drawList, i, hasLayout ? layout : null, ms);
                isAnyDrawn = true;
            }

            if (isGamepad)
                isAnyDrawn |= DrawCrossHotbars(drawList, bars, ms);
        }

        if (!isAnyDrawn)
            DrawJobActions(ms);

        status.Append($"{(isAnyDrawn ? "showing hotbars" : "showing a row of the job's actions, no hotbar to show")}, {(isGamepad ? "gamepad" : "mouse")} mode, turned on 0x{shownBars:X}, "
            + $"saved hotbars {(slots != null ? "loaded" : "not ready")}, player {(DalamudApi.ObjectTable.LocalPlayer != null ? "found" : "not found")}, game's hotbars {CountGameHotbars()}{bars}");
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
        var lastIcon = shape.firstIcon + shape.spacing * new Vector2(shape.columns - 1, 12 / shape.columns - 1);
        usedAreas.Add((pos + shape.firstIcon * scale, pos + (lastIcon + new Vector2(iconSize)) * scale));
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
            DrawCrossGroup(drawList, bar, i, pos + new Vector2(crossGroups[group], crossGroupsY) * scale, scale, ms);
        }

        usedAreas.Add((pos + new Vector2(crossGroups[0], crossGroupsY + 5) * scale, pos + new Vector2(crossGroups[3] + 128, crossGroupsY + 97) * scale));

        // Halves are counted over all sets: set 1 left, set 1 right, set 2 left...
        var set = bar - hotbarCount;
        var shownHalves = new HashSet<int> { set * 2, set * 2 + 1 };
        var isPvPSetting = GetOption(UiConfigOption.HotbarCrossSetPvpModeActive) != 0;
        var operation = GetOption(UiConfigOption.HotbarCrossOperation); // 0 is hold, 1 is toggle, 2 is both
        status.Append($", active set {GetOption(UiConfigOption.HotbarCrossActiveSetPvP)}, display type {displayType}, operation {operation}, PvP settings {(isPvPSetting ? 1 : 0)}");

        // Double cross hotbars, used by pressing a trigger twice. That isn't recorded, so they are always shown
        var isDoubleCrossEnabled = GetOption(isPvPSetting ? UiConfigOption.HotbarWXHBEnablePvP : UiConfigOption.HotbarWXHBEnable) != 0;
        var doubleCrossLeft = GetOption(isPvPSetting ? UiConfigOption.HotbarWXHBSetLeftPvP : UiConfigOption.HotbarWXHBSetLeft);
        var doubleCrossRight = GetOption(isPvPSetting ? UiConfigOption.HotbarWXHBSetRightPvP : UiConfigOption.HotbarWXHBSetRight);
        var hasAllButtons = GetOption(isPvPSetting ? UiConfigOption.HotbarWXHB8ButtonPvP : UiConfigOption.HotbarWXHB8Button) != 0;
        var isSeparate = GetOption(UiConfigOption.HotbarWXHBFreeLayout) != 0;
        status.Append($", double cross {(isDoubleCrossEnabled ? 1 : 0)} (left {doubleCrossLeft}, right {doubleCrossRight}, 8 buttons {(hasAllButtons ? 1 : 0)}, separate {(isSeparate ? 1 : 0)}, always shown {GetOption(UiConfigOption.HotbarWXHBDisplay)})");
        if (isDoubleCrossEnabled && operation == 0)
        {
            DrawDoubleCross("_ActionDoubleCrossL", "double cross left", doubleCrossLeft, 0);
            DrawDoubleCross("_ActionDoubleCrossR", "double cross right", doubleCrossRight, 2);
        }

        // Expanded hold, used by holding a trigger and then the other. The settings are named after the second one
        var isExpandedEnabled = GetOption(isPvPSetting ? UiConfigOption.HotbarCrossAdvancedSettingPvp : UiConfigOption.HotbarCrossAdvancedSetting) != 0;
        var leftToRight = GetOption(isPvPSetting ? UiConfigOption.HotbarCrossAdvancedSettingRightPvp : UiConfigOption.HotbarCrossAdvancedSettingRight);
        var rightToLeft = GetOption(isPvPSetting ? UiConfigOption.HotbarCrossAdvancedSettingLeftPvp : UiConfigOption.HotbarCrossAdvancedSettingLeft);
        status.Append($", expanded hold {(isExpandedEnabled ? 1 : 0)} (left to right {leftToRight}, right to left {rightToLeft})");
        if (isExpandedEnabled && operation != 1)
        {
            DrawExpanded("L \u2192 R", "expanded left to right", leftToRight, 0);
            DrawExpanded("R \u2192 L", "expanded right to left", rightToLeft, 2);
        }
        return true;

        void DrawDoubleCross(string addonName, string name, uint value, int column)
        {
            var half = GetHalf(value, set);
            if (half < 0 || !HasSlots(half, hasAllButtons)) return;

            var halfScale = scale;
            var halfPos = Vector2.Zero;
            var source = "above";
            if (TryGetLayout(addonName, out var halfLayout))
            {
                halfPos = GetLayoutPosition(halfLayout, new Vector2(halfWidth, 140), out halfScale) + new Vector2(0, 18) * halfScale;
                source = "HUD layout";
            }

            // The game shows it in place of the cross hotbar if it isn't separate, so its own position can be a bad one
            if (source == "above" || !isSeparate && IsAreaUsed(GetHalfArea(halfPos, halfScale), 10 * halfScale))
            {
                halfScale = scale;
                halfPos = GetFreePosition(pos, scale, column);
                source = "above";
            }

            DrawHalf(drawList, half, hasAllButtons, halfPos, halfScale, ms);
            if (hasAllButtons)
                shownHalves.Add(half);
            status.Append($", {name} is {GetHalfName(half)} ({source})");
        }

        void DrawExpanded(string label, string name, uint value, int column)
        {
            var half = GetHalf(value, set);
            if (half < 0 || !HasSlots(half, true) || !shownHalves.Add(half)) return;

            var halfPos = GetFreePosition(pos, scale, column);
            DrawHalf(drawList, half, true, halfPos, scale, ms);
            PlaybackControlsUI.DrawGameText(drawList, label, halfPos + new Vector2(halfWidth / 2, -8) * scale, 14 * scale, scale);
            status.Append($", {name} is {GetHalfName(half)} (above)");
        }
    }

    private static uint GetOption(UiConfigOption option) => DalamudApi.GameConfig.TryGet(option, out uint value) ? value : 0;

    // 0-15 are the halves of the 8 sets, 16-17 are of the next set and 18-19 of the previous set
    private static int GetHalf(uint value, int set) => value switch
    {
        < 16 => (int)value,
        < 20 => (set + (value < 18 ? 1 : 7)) % 8 * 2 + (int)value % 2,
        _ => -1
    };

    private static string GetHalfName(int half) => $"set {half / 2 + 1} {(half % 2 == 0 ? "left" : "right")}";

    private static HotbarSlot* GetHalfSlot(int half, int slot) => GetSlot((uint)(hotbarCount + half / 2), (uint)(half % 2 * 8 + slot));

    // The first 4 slots are the D-pad
    private static bool HasSlots(int half, bool hasAllButtons)
    {
        for (var i = hasAllButtons ? 0 : 4; i < 8; i++)
        {
            if (GetHalfSlot(half, i)->CommandType != HotbarSlotType.Empty) return true;
        }
        return false;
    }

    private static (Vector2 min, Vector2 max) GetHalfArea(Vector2 pos, float scale) => (pos + new Vector2(0, 5) * scale, pos + new Vector2(halfWidth, 97) * scale);

    private static bool IsAreaUsed((Vector2 min, Vector2 max) area, float margin) =>
        usedAreas.Exists(a => a.min.X < area.max.X - margin && a.max.X > area.min.X + margin && a.min.Y < area.max.Y - margin && a.max.Y > area.min.Y + margin);

    // The nearest free row above the cross hotbar, or below it if there is none
    private static Vector2 GetFreePosition(Vector2 crossPos, float scale, int column)
    {
        const int rowHeight = 112;
        var first = crossPos + new Vector2(crossGroups[column], crossGroupsY - rowHeight) * scale;
        var screenMin = ImGuiHelpers.MainViewport.Pos;
        var screenMax = screenMin + ImGuiHelpers.MainViewport.Size;
        for (var i = 0; i < 16; i++)
        {
            var row = i < 8 ? -i : i - 6;
            var pos = first + new Vector2(0, row * rowHeight * scale);
            var area = GetHalfArea(pos, scale);
            area.min.Y -= 13 * scale; // Space for the label
            if (area.min.Y >= screenMin.Y && area.max.Y <= screenMax.Y && !IsAreaUsed(area, 0)) return pos;
        }
        return first;
    }

    // Changing sets isn't recorded, so this is the last one used in PvP, or else the first one with something in it
    private static int GetCrossHotbar()
    {
        if (DalamudApi.GameConfig.TryGet(UiConfigOption.HotbarCrossActiveSetPvP, out uint set) && set < barCount - hotbarCount && filledSlots[hotbarCount + set] > 0)
            return hotbarCount + (int)set;
        return Array.FindIndex(filledSlots, hotbarCount, count => count > 0);
    }

    private static void DrawHalf(ImDrawListPtr drawList, int half, bool hasAllButtons, Vector2 pos, float scale, uint ms)
    {
        usedAreas.Add(GetHalfArea(pos, scale));
        var bar = hotbarCount + half / 2;
        var firstGroup = half % 2 * 2;
        if (hasAllButtons)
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
        for (var i = 0; i < recorder.Buttons.Count; i++)
            DrawIcon(drawList, recorder, HotbarSlotType.Action, GetButtonAction(recorder, recorder.Buttons[i], ms), 0, pos + new Vector2(i * (size.X + spacing), 0), size, ms);
        var rowSize = new Vector2(recorder.Buttons.Count * (size.X + spacing), size.Y);
        ImGui.Dummy(rowSize);
        ImGui.End();
        usedAreas.Add((pos, pos + rowSize));
    }

    // For the player that is targeted, or else the recording player
    private static void DrawAbilities(StringBuilder status, uint ms)
    {
        AddPlaybackArea();

        var target = (DalamudApi.TargetManager.Target ?? DalamudApi.TargetManager.FocusTarget) as IPlayerCharacter;
        var player = recorder;
        if (target != null && target.EntityId != DalamudApi.ObjectTable.LocalPlayer?.EntityId && players.TryGetValue(target.EntityId, out var other) && other.Job != 0)
            player = other;
        if (player == null) return;

        var config = ARealmRecorded.Config;
        var scale = AtkUnitBase.GetGlobalUIScale();
        var recentSize = new Vector2(recentCount * 42, 40) * scale;
        var isRecentMoved = config.RecentAbilitiesX >= 0;
        if (config.EnableRecentAbilities && isRecentMoved)
            AddUsedArea(ClampToScreen(new Vector2(config.RecentAbilitiesX - recentSize.X, config.RecentAbilitiesY), recentSize), recentSize);

        if (player != recorder)
        {
            status.Append($", clicked player's job {player.Job}, {(config.EnableTargetAbilities ? $"{player.Buttons.Count} icons" : "turned off")}");
            if (config.EnableTargetAbilities)
                DrawTargetAbilities(target, player, scale, ms);
        }

        status.Append($", recent abilities {(config.EnableRecentAbilities ? "on" : "off")}");
        if (config.EnableRecentAbilities)
            DrawRecentAbilities(player, isRecentMoved, recentSize, scale, ms);
    }

    private static void DrawTargetAbilities(IPlayerCharacter target, Player player, float scale, uint ms)
    {
        ReadStatuses(target);

        var iconSpacing = 46 * scale;
        var size = new Vector2((player.Buttons.Count + 1) * iconSpacing, iconSize * scale); // The first one is the job
        var config = ARealmRecorded.Config;
        var pos = config.TargetAbilitiesX >= 0 ? ClampToScreen(new Vector2(config.TargetAbilitiesX, config.TargetAbilitiesY), size) : GetFreeSpace(size, scale);
        AddUsedArea(pos, size);

        var drawList = BeginDragWindow("Replay Target Abilities", pos, size, Vector2.Zero, ref config.TargetAbilitiesX, ref config.TargetAbilitiesY);
        var icon = new Vector2(iconSize * scale);
        if (DalamudApi.TextureProvider.TryGetFromGameIcon(new GameIconLookup(62100 + player.Job), out var jobTexture))
            drawList.AddImage(jobTexture.GetWrapOrEmpty().Handle, pos, pos + icon);
        if (!ReplayNames.TryGetName(target.EntityId, out var name))
            name = target.Name.TextValue;
        if (pos.X - ImGuiHelpers.MainViewport.Pos.X > 180 * scale)
            PlaybackControlsUI.DrawGameText(drawList, name, pos + new Vector2(-6, 14) * scale, 16 * scale, scale, 1);
        else // No space on the left
            PlaybackControlsUI.DrawGameText(drawList, name, pos + new Vector2(0, -20) * scale, 16 * scale, scale, 0);

        for (var i = 0; i < player.Buttons.Count; i++)
        {
            var button = player.Buttons[i];
            var iconPos = pos + new Vector2((i + 1) * iconSpacing, 0);
            var last = button.Uses.FindLastIndex(use => use.ms <= ms);
            if (last < 0 || ms - button.Uses[last].ms >= litMS)
            {
                DrawIcon(drawList, player, HotbarSlotType.Action, GetButtonAction(player, button, ms), 0, iconPos, icon, ms);
                continue;
            }

            // Lit with the action that was used, which can already have turned into the next one
            DrawTexture(drawList, button.Uses[last].action, iconPos, icon, 1);
            var light = 1 - (float)(ms - button.Uses[last].ms) / litMS;
            drawList.AddRectFilled(iconPos, iconPos + icon, GetAlpha(0.5f * light) | 0xFFFFFF, icon.X * 0.1f);
            drawList.AddRect(iconPos, iconPos + icon, GetAlpha(0.4f + 0.6f * light) | 0xFFD080, icon.X * 0.1f, ImDrawFlags.None, 3 * scale);
        }
        EndDragWindow();
    }

    // Everything here only depends on the playback time, so it's also right after rewinding and at any speed
    private static void DrawRecentAbilities(Player player, bool isMoved, Vector2 size, float scale, uint ms)
    {
        var config = ARealmRecorded.Config;
        var pos = isMoved ? ClampToScreen(new Vector2(config.RecentAbilitiesX - size.X, config.RecentAbilitiesY), size) : GetFreeSpace(size, scale);
        var icon = new Vector2(size.Y);
        var spacing = size.X / recentCount;
        var right = pos.X + size.X;

        // Each new action moves the older ones to the left
        var first = player.Actions.FindLastIndex(use => use.ms <= ms);
        var shift = 0f;
        var icons = new List<(uint action, float x, float alpha)>();
        for (var i = first; i >= 0 && ms - player.Actions[i].ms < recentMS && shift < recentCount; i--)
        {
            var age = ms - player.Actions[i].ms;
            var slide = MathF.Min((float)age / recentSlideMS, 1);
            shift += slide * (2 - slide);
            var alpha = MathF.Min(MathF.Min(slide, (float)(recentMS - age) / recentFadeMS), recentCount + 1 - shift);
            icons.Add((player.Actions[i].action, right - shift * spacing, Math.Clamp(alpha, 0, 1)));
        }

        const string window = "Replay Recent Abilities";
        if (icons.Count == 0 && draggedWindow != window) return;

        // Only as big as the icons in it, so that it doesn't block clicks on players
        var left = icons.Count > 0 ? MathF.Min(icons[^1].x, right - icon.X) : right - icon.X;
        var drawList = BeginDragWindow(window, new Vector2(left, pos.Y), new Vector2(right - left, size.Y), new Vector2(right - left, 0), ref config.RecentAbilitiesX, ref config.RecentAbilitiesY);
        foreach (var (action, x, alpha) in icons)
            DrawTexture(drawList, action, new Vector2(x, pos.Y), icon, alpha);
        EndDragWindow();
    }

    private static uint GetAlpha(float alpha) => (uint)(alpha * 255) << 24;

    private static void DrawTexture(ImDrawListPtr drawList, uint action, Vector2 pos, Vector2 size, float alpha)
    {
        var icon = DalamudApi.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(action)?.Icon ?? 0;
        if (icon == 0 || !DalamudApi.TextureProvider.TryGetFromGameIcon(new GameIconLookup(icon), out var texture)) return;
        drawList.AddImageRounded(texture.GetWrapOrEmpty().Handle, pos, pos + size, Vector2.Zero, Vector2.One, GetAlpha(alpha) | 0xFFFFFF, size.X * 0.1f);
    }

    // An invisible button takes the clicks, so dragging doesn't also click on what is behind it
    private static ImDrawListPtr BeginDragWindow(string name, Vector2 pos, Vector2 size, Vector2 savedCorner, ref int savedX, ref int savedY)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGui.SetNextWindowPos(pos);
        ImGui.SetNextWindowSize(size);
        ImGui.Begin(name, ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav);
        ImGui.InvisibleButton("Drag", size);

        if (ImGui.IsItemActivated())
        {
            draggedWindow = name;
            isDragged = false;
            dragOffset = pos + savedCorner - ImGui.GetMousePos();
        }

        if (draggedWindow == name)
        {
            if (ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                var saved = Vector2.Max(ImGui.GetMousePos() + dragOffset - ImGuiHelpers.MainViewport.Pos, Vector2.Zero);
                savedX = (int)saved.X;
                savedY = (int)saved.Y;
                isDragged = true;
            }
            else if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                draggedWindow = null;
                if (isDragged)
                    ARealmRecorded.Config.Save();
            }
        }

        var drawList = ImGui.GetWindowDrawList();
        drawList.PushClipRectFullScreen();
        return drawList;
    }

    private static void EndDragWindow()
    {
        ImGui.GetWindowDrawList().PopClipRect();
        ImGui.End();
        ImGui.PopStyleVar(3);
    }

    private static void AddUsedArea(Vector2 pos, Vector2 size) => usedAreas.Add((pos, pos + size));

    // The game's playback window and the buttons above it
    private static void AddPlaybackArea()
    {
        var addon = (AtkUnitBase*)DalamudApi.GameGui.GetAddonByName("ContentsReplayPlayer").Address;
        if (addon == null || !addon->IsVisible || addon->RootNode == null) return;

        var pos = new Vector2(addon->X, addon->Y) + ImGuiHelpers.MainViewport.Pos;
        var buttons = new Vector2(0, 40 * ImGuiHelpers.GlobalScale);
        AddUsedArea(pos - buttons, new Vector2(addon->RootNode->GetWidth(), addon->RootNode->GetHeight()) * addon->Scale + buttons);
    }

    // Positions are saved relative to the screen
    private static Vector2 ClampToScreen(Vector2 pos, Vector2 size) =>
        ImGuiHelpers.MainViewport.Pos + Vector2.Clamp(pos, Vector2.Zero, Vector2.Max(ImGuiHelpers.MainViewport.Size - size, Vector2.Zero));

    // In the middle of the screen, just above the lowest hotbar there
    private static Vector2 GetFreeSpace(Vector2 size, float scale)
    {
        var screenPos = ImGuiHelpers.MainViewport.Pos;
        var screenSize = ImGuiHelpers.MainViewport.Size;
        var gap = 8 * scale;
        var start = screenPos + new Vector2((screenSize.X - size.X) / 2, screenSize.Y - size.Y - 100 * scale);

        var lowest = 0f;
        foreach (var (min, max) in usedAreas)
        {
            if (min.X < start.X + size.X && max.X > start.X && min.Y > screenPos.Y + screenSize.Y / 2)
                lowest = MathF.Max(lowest, min.Y);
        }
        if (lowest > 0)
            start.Y = lowest - size.Y - gap;

        for (var pos = start; pos.Y >= screenPos.Y; pos.Y -= gap)
        {
            if (!IsAreaUsed((pos, pos + size), 0)) return pos;
        }
        return start;
    }

    private static void ReadStatuses(IPlayerCharacter player)
    {
        statuses.Clear();
        if (player == null) return;
        foreach (var status in player.StatusList)
            statuses.Add(status.StatusId);
    }

    private static uint GetButtonAction(Player player, Button button, uint ms) =>
        GetReplacement(player, button.Route != 0 ? GetComboAction(player, button.Route, ms) : button.Action, ms);

    // What an action has turned into, the ones with other conditions stay the original action
    private static uint GetReplacement(Player player, uint id, uint ms)
    {
        const int status = 2, targetStatus = 12, combo = 8, pvpCombo = 10;
        if (!replacements.TryGetValue(id, out var list)) return id;

        foreach (var (action, type, param) in list)
        {
            if (type is status or targetStatus && statuses.Contains(param)) return action;
        }

        if (!list.Exists(replacement => replacement.type is combo or pvpCombo)) return id;
        for (var i = player.Actions.FindLastIndex(use => use.ms <= ms); i >= 0 && ms - player.Actions[i].ms < comboMS; i--)
        {
            var last = player.Actions[i].action == id ? -1 : list.FindIndex(replacement => replacement.action == player.Actions[i].action);
            if (last < 0 && player.Actions[i].action != id) continue;
            return last + 1 < list.Count && list[last + 1].type is combo or pvpCombo ? list[last + 1].action : id;
        }
        return id;
    }

    private static void DrawSlot(ImDrawListPtr drawList, HotbarSlot* slot, Vector2 pos, Vector2 size, uint ms)
    {
        if (slot->CommandType == HotbarSlotType.Empty) return;

        // What the slot looks like right now, this also finds the icons of macros and of actions that turn into another
        var type = slot->ApparentSlotType;
        var id = slot->ApparentActionId;
        ushort param;
        if (DalamudApi.ObjectTable.LocalPlayer != null)
            RaptureHotbarModule.GetSlotAppearance(&type, &id, &param, Common.UIModule->GetRaptureHotbarModule(), slot);

        if (slot->CommandType == HotbarSlotType.PvPCombo && GetComboAction(recorder, slot->CommandId, ms) is var comboAction and not 0)
        {
            type = HotbarSlotType.Action;
            id = GetReplacement(recorder, comboAction, ms);
        }

        DrawIcon(drawList, recorder, type, id, type != HotbarSlotType.Action ? slot->GetIconIdForSlot(type, id) : 0, pos, size, ms);
    }

    private static void DrawIcon(ImDrawListPtr drawList, Player player, HotbarSlotType type, uint id, int iconID, Vector2 pos, Vector2 size, uint ms)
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
                DrawCooldown(drawList, player, action.Value, pos, size, ms);
        }

        if (!isLimitBreak) return;
        if (player == recorder)
            DrawLimitGauge(drawList, pos, size, ms);
        else
            drawList.AddRectFilled(pos, pos + size, 0xB0000000, size.X * 0.1f); // Unknown for other players, only lit when it's used
    }

    private static void DrawCooldown(ImDrawListPtr drawList, Player player, Lumina.Excel.Sheets.Action action, Vector2 pos, Vector2 size, uint ms)
    {
        var charges = Math.Max((int)action.MaxCharges, 1);
        var isUsable = true;
        if (action.CooldownGroup is not 0 and not globalCooldownGroup && TryGetCooldown(player, action.CooldownGroup, ms, out var remaining, out var recast, out var chargesLeft))
        {
            charges = chargesLeft;
            isUsable = charges > 0;
            DrawSweep(drawList, pos, size, remaining / recast, isUsable ? 0x50000000 : 0xB0000000);
            DrawText(drawList, MathF.Ceiling(remaining).ToString("0"), pos + size / 2, size.Y * 0.5f, 0.5f);
        }

        if (isUsable && (action.CooldownGroup == globalCooldownGroup || action.AdditionalCooldownGroup == globalCooldownGroup) && TryGetCooldown(player, globalCooldownGroup, ms, out remaining, out recast, out _))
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
    private static uint GetComboAction(Player player, uint route, uint ms)
    {
        if (DalamudApi.DataManager.GetExcelSheet<ActionComboRoute>().GetRowOrDefault(route) is not { } row) return 0;

        for (var i = player.Actions.FindLastIndex(use => use.ms <= ms); i >= 0 && ms - player.Actions[i].ms < comboMS; i--)
        {
            var action = comboReplacements.GetValueOrDefault((route, player.Actions[i].action), player.Actions[i].action);
            for (var j = 0; j < row.Action.Count; j++)
            {
                if (row.Action[j].RowId != action) continue;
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
        players.Clear();
        recorder = null;
        limitGauge.Clear();
        draggedWindow = null;
        lastStatus = null;
    }
}
