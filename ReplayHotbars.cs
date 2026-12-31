using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Config;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Hypostasis.Game.Structures;
using Lumina.Excel.Sheets;
using HotbarSlot = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlot;
using HotbarSlotType = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlotType;

namespace ARealmRecorded;

// Draws the recording player's saved PvP hotbars where the game's hidden ones are.
// It is only a picture: there is nothing to click, and the game's hotbars and cooldowns are never changed
public static unsafe class ReplayHotbars
{
    private const int barCount = 10;
    private const int slotCount = 12;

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

    private record struct Use(uint MS, long ReadyMS, int RecastMS, int Charges);

    private static readonly Dictionary<byte, List<Use>> cooldowns = [];
    private static readonly List<(uint ms, uint action)> actions = [];
    private static readonly List<(uint ms, uint value, uint max)> limitGauge = [];
    private static uint recorderJob;
    private static HotbarSlot* slots; // Copies of the saved slots

    public static void Load(FFXIVReplay* replay)
    {
        Clear();

        var recorder = FindRecorder(replay);
        if (recorder == 0) return;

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
                if (saved.CommandType != HotbarSlotType.Empty)
                    slot->Set(uiModule, saved.CommandType, saved.CommandId);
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
    }

    public static void Draw()
    {
        if (!ARealmRecorded.Config.EnableHotbars || recorderJob == 0 || DalamudApi.ObjectTable.LocalPlayer == null) return;

        if (slots == null)
            LoadSlots();
        if (slots == null) return;

        // Which hotbars are turned on in the character configuration
        if (!DalamudApi.GameConfig.TryGet(UiControlOption.HotbarDisp, out uint shownBars)) return;

        var ms = (uint)Math.Max(Common.ContentsReplayModule->seek.ToMilliseconds(), 0);
        var drawList = ImGui.GetBackgroundDrawList(ImGuiHelpers.MainViewport);
        for (var i = 0; i < barCount; i++)
        {
            if ((shownBars & 1 << i) == 0) continue;

            var addon = (AddonActionBarBase*)DalamudApi.GameGui.GetAddonByName(i == 0 ? "_ActionBar" : $"_ActionBar{i:00}").Address;
            if (addon == null || !addon->AtkUnitBase.IsReady || addon->RaptureHotbarId >= barCount) continue;

            var count = Math.Min(addon->ActionBarSlotVector.Count, slotCount);
            for (var j = 0; j < count; j++)
            {
                var icon = addon->ActionBarSlotVector[j].Icon;
                if (icon == null) continue;

                GetNodeRect(&icon->AtkResNode, out var pos, out var size);
                if (size.X > 0)
                    DrawSlot(drawList, GetSlot(addon->RaptureHotbarId, (uint)j), pos + ImGuiHelpers.MainViewport.Pos, size, ms);
            }
        }
    }

    // Hidden windows don't update their nodes' screen position
    private static void GetNodeRect(AtkResNode* node, out Vector2 pos, out Vector2 size)
    {
        pos = Vector2.Zero;
        size = new Vector2(node->Width, node->Height);
        for (; node != null; node = node->ParentNode)
        {
            var scale = new Vector2(node->ScaleX, node->ScaleY);
            pos = new Vector2(node->X, node->Y) + pos * scale;
            size *= scale;
        }
    }

    private static void DrawSlot(ImDrawListPtr drawList, HotbarSlot* slot, Vector2 pos, Vector2 size, uint ms)
    {
        if (slot->CommandType == HotbarSlotType.Empty) return;

        // What the slot looks like right now, this also finds the icons of macros and of actions that turn into another
        HotbarSlotType type;
        uint id;
        ushort param;
        RaptureHotbarModule.GetSlotAppearance(&type, &id, &param, Common.UIModule->GetRaptureHotbarModule(), slot);

        if (slot->CommandType == HotbarSlotType.PvPCombo && GetComboAction(slot->CommandId, ms) is var comboAction and not 0)
        {
            type = HotbarSlotType.Action;
            id = comboAction;
        }

        var iconID = slot->GetIconIdForSlot(type, id);
        if (iconID <= 0) return;

        var end = pos + size;
        var texture = DalamudApi.TextureProvider.GetFromGameIcon(new GameIconLookup((uint)iconID)).GetWrapOrEmpty();
        drawList.AddImageRounded(texture.Handle, pos, end, Vector2.Zero, Vector2.One, 0xFFFFFFFF, size.X * 0.1f);

        var isLimitBreak = type == HotbarSlotType.GeneralAction && id == limitBreakGeneralAction;
        if (type == HotbarSlotType.GeneralAction && id == sprintGeneralAction)
        {
            type = HotbarSlotType.Action;
            id = sprintAction;
        }

        if (type == HotbarSlotType.Action && DalamudApi.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id) is { } action)
        {
            isLimitBreak = action.ActionCategory.RowId == limitBreakCategory && action.IsPlayerAction;
            if (!isLimitBreak)
                DrawCooldown(drawList, action, pos, size, ms);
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
        recorderJob = 0;
    }
}
