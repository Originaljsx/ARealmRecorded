using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Dalamud.Game.Gui.NamePlate;
using Hypostasis.Game.Structures;

namespace ARealmRecorded;

// The game shows job names during playback, but the real ones are still in the recording
public static unsafe partial class ReplayNames
{
    private const ushort playerSpawnLength = 664;
    private const int nameOffset = 0x252;
    private const int nameLength = 32;

    private static readonly Dictionary<uint, string> names = [];

    [GeneratedRegex(@"^[A-Za-z'\-]{2,15} [A-Za-z'\-]{2,15}$")]
    private static partial Regex NameRegex();

    public static void Initialize()
    {
        DalamudApi.NamePlateGui.OnNamePlateUpdate += OnNamePlateUpdate;
        DalamudApi.NamePlateGui.RequestRedraw();
    }

    public static void Load(FFXIVReplay* replay)
    {
        names.Clear();

        FFXIVReplay.DataSegment* segment;
        for (var offset = 0u; (segment = replay->GetDataSegment(offset)) != null; offset += segment->Length)
        {
            if (segment->dataLength != playerSpawnLength || segment->objectID >> 28 != 1) continue;

            var length = 0;
            while (length < nameLength && segment->Data[nameOffset + length] != 0)
                length++;

            var name = Encoding.UTF8.GetString(segment->Data + nameOffset, length);
            if (NameRegex().IsMatch(name))
                names[segment->objectID] = name;
        }

        DalamudApi.NamePlateGui.RequestRedraw();
    }

    public static void Clear()
    {
        if (names.Count == 0) return;
        names.Clear();
        DalamudApi.NamePlateGui.RequestRedraw();
    }

    public static bool TryGetName(uint entityID, out string name)
    {
        name = null;
        return ARealmRecorded.Config.EnableRealNames && names.TryGetValue(entityID, out name);
    }

    private static void OnNamePlateUpdate(INamePlateUpdateContext context, IReadOnlyList<INamePlateUpdateHandler> handlers)
    {
        if (!ARealmRecorded.Config.EnableRealNames || names.Count == 0 || !Common.ContentsReplayModule->InPlayback) return;

        var localPlayer = DalamudApi.ObjectTable.LocalPlayer?.EntityId;
        foreach (var handler in handlers)
        {
            if (handler.NamePlateKind != NamePlateKind.PlayerCharacter || handler.PlayerCharacter is not { } player) continue;
            if (player.EntityId == localPlayer) continue; // Already real, or hidden by Hide Own Name
            if (names.TryGetValue(player.EntityId, out var name))
                handler.NameParts.Text = name;
        }
    }

    public static void Dispose()
    {
        DalamudApi.NamePlateGui.OnNamePlateUpdate -= OnNamePlateUpdate;
        Clear();
    }
}
