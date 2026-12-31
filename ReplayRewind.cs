using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Hypostasis.Game.Structures;

namespace ARealmRecorded;

// Rewinds Crystalline Conflict without reloading the arena. Everyone stays spawned for the whole match,
// so it's enough to put their state back. Packets are told apart by size because opcodes change every patch
public static unsafe class ReplayRewind
{
    private const ushort statusListLength = 384; // Bigger ones are spawns, party lists, multi target actions and the scoreboard
    private const ushort actionLength = 120;
    private const ushort objectSpawnLength = 64;
    private const ushort resultsLength = 872;
    private const ushort actorControlLength = 24;
    private const ushort setAliveCategory = 2; // 1 = Alive, 2 = Dead

    private readonly record struct Key(uint ObjectID, ushort Opcode, ushort Length, ulong Type, uint SubType);

    private static uint? pendingMS;

    public static bool IsPending => pendingMS != null;

    public static void Request(uint ms) => pendingMS = ms;

    public static void Cancel() => pendingMS = null;

    // Returns the time if it couldn't be done and the arena has to be reloaded instead
    public static uint? Update(ContentsReplayModule* contentsReplayModule, FFXIVReplay* replay)
    {
        if (pendingMS is not { } ms) return null;
        pendingMS = null;

        var packets = GetPackets(replay, ms, (uint)contentsReplayModule->overallDataOffset, out var targetOffset);
        if (packets == null) return ms;

        ResetHealth();
        foreach (var offset in packets)
            contentsReplayModule->ReplayPacket(replay->GetDataSegment(offset));

        contentsReplayModule->overallDataOffset = targetOffset;
        contentsReplayModule->seek = ms / 1000f;
        return null;
    }

    private static List<uint> GetPackets(FFXIVReplay* replay, uint ms, uint currentOffset, out uint targetOffset)
    {
        var start = replay->chapters[0]->offset;
        var latest = new Dictionary<Key, uint>();
        var statusLists = new Dictionary<uint, uint>();
        var sinceStatusList = new Dictionary<uint, List<uint>>();
        var hasAliveState = new HashSet<uint>();
        var needsAliveState = new HashSet<uint>();
        var packets = new HashSet<uint>();

        targetOffset = 0;
        var offset = 0u;
        FFXIVReplay.DataSegment* segment;

        for (; (segment = replay->GetDataSegment(offset)) != null && segment->ms < ms; offset += segment->Length)
        {
            var id = segment->objectID;
            if (segment->dataLength == statusListLength)
            {
                statusLists[id] = offset;
                sinceStatusList.Remove(id);
                continue;
            }

            if (offset < start || !IsState(segment)) continue;

            if (IsAliveState(segment))
                hasAliveState.Add(id);

            // These add and remove statuses, so all of them are needed
            if (segment->dataLength is actorControlLength or 96)
            {
                if (!sinceStatusList.TryGetValue(id, out var list))
                    sinceStatusList[id] = list = [];
                list.Add(offset);
            }

            latest[GetKey(segment)] = offset;
        }

        if (segment == null) return null;
        targetOffset = offset;

        for (; (segment = replay->GetDataSegment(offset)) != null; offset += segment->Length)
        {
            if (offset < currentOffset)
            {
                // The match is over, only a reload brings it back
                if (segment->dataLength == resultsLength) return null;

                if (IsAliveState(segment) && !hasAliveState.Contains(segment->objectID))
                    needsAliveState.Add(segment->objectID);
            }
            else if (needsAliveState.Count == 0)
            {
                break;
            }

            // Died for the first time after this point, use the packet from when they came back
            if (IsAliveState(segment) && *(uint*)(segment->Data + 4) == 1 && needsAliveState.Remove(segment->objectID))
            {
                hasAliveState.Add(segment->objectID);
                packets.Add(offset);
            }
        }

        if (needsAliveState.Count > 0) return null;

        var revives = packets.Order().ToList();
        packets.Clear();
        packets.UnionWith(latest.Values);
        packets.UnionWith(statusLists.Values);
        foreach (var list in sinceStatusList.Values)
            packets.UnionWith(list);
        return [.. revives, .. packets.Order()];
    }

    private static bool IsAliveState(FFXIVReplay.DataSegment* segment) =>
        segment->dataLength == actorControlLength && *(ushort*)segment->Data == setAliveCategory && segment->objectID >> 28 == 1; // Players only, pets don't come back

    private static bool IsState(FFXIVReplay.DataSegment* segment) =>
        segment->opcode < 0xF000
        && segment->dataLength < statusListLength
        && segment->dataLength is not (actionLength or objectSpawnLength)
        && (segment->dataLength != 32 || *(ushort*)segment->Data < 0x1000); // Casts, they start with the action

    private static Key GetKey(FFXIVReplay.DataSegment* segment) => new(segment->objectID, segment->opcode, segment->dataLength,
        segment->dataLength switch
        {
            actorControlLength => *(ushort*)segment->Data,
            32 or 40 => *(ulong*)segment->Data,
            _ => 0
        },
        segment->dataLength is 32 or 40 ? *(uint*)(segment->Data + 8) : 0);

    // Health is only sent when it changes, so nothing would refill someone who hasn't been hit yet
    private static void ResetHealth()
    {
        for (int i = 0; i < 100; i++)
        {
            var o = CharacterManager.Instance()->BattleCharas[i].Value;
            if (o == null || o->Character.GameObject.GetObjectKind() != ObjectKind.Pc) continue;
            o->Character.Health = o->Character.MaxHealth;
            o->Character.Mana = o->Character.MaxMana;
        }
    }
}
