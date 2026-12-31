using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Hypostasis.Game.Structures;

namespace ARealmRecorded;

// Adds the checkpoints and overtime of a Crystalline Conflict match to the chapter list. Only changes the replay in memory
public static unsafe class ReplayEvents
{
    private const uint leadMS = 2_500; // Start a bit before the event
    private const byte eventChapterType = 3; // Listed by the game and not used for anything else
    private const int maxChapters = 64;

    // Packets are found by size and content because opcodes change every patch
    private const ushort directorUpdateLength = 40;
    private const ushort directorUpdateCategory = 109;
    private const uint overtimeUpdate = 0x4000_0010;
    private const uint teamProgressUpdate = 0x17; // Team, furthest the crystal has been (1000 = goal)
    private const uint checkpointUpdate = 0x1A; // Team, checkpoint progress (100 = broken)
    private const uint checkpointPosition = 500;

    private static readonly string[] teamNames = [ "Astra", "Umbra" ];
    private static readonly nint[] labels = new nint[maxChapters];

    public static void Load(FFXIVReplay* replay)
    {
        Clear();
        if (replay->chapters.length != 1) return;

        var start = replay->chapters[0]->ms;
        var length = 1;
        foreach (var (ms, name) in FindEvents(replay))
        {
            var chapterMS = Math.Max(ms - Math.Min(ms, leadMS), start + 1);
            if (length >= maxChapters || replay->FindNextDataSegment(chapterMS, out var offset) == null) break;

            var chapter = replay->chapters[length];
            chapter->type = eventChapterType;
            chapter->offset = offset;
            chapter->ms = chapterMS;

            var time = TimeSpan.FromMilliseconds(ms - start);
            labels[length] = Marshal.StringToCoTaskMemUTF8($"[{length + 1}] {time:hh\\:mm\\:ss} {name}");
            length++;
        }

        replay->chapters.length = length;
    }

    public static void Clear()
    {
        for (int i = 0; i < labels.Length; i++)
        {
            Marshal.FreeCoTaskMem(labels[i]);
            labels[i] = nint.Zero;
        }
    }

    public static nint GetLabel(int chapter) => chapter is >= 0 and < maxChapters ? labels[chapter] : nint.Zero;

    // The first time each team reaches and breaks the checkpoint, and the start of overtime
    private static List<(uint ms, string name)> FindEvents(FFXIVReplay* replay)
    {
        var events = new List<(uint, string)>();
        var reached = new bool[teamNames.Length];
        var broken = new bool[teamNames.Length];
        var overtime = false;

        FFXIVReplay.DataSegment* segment;
        for (var offset = replay->chapters[0]->offset; (segment = replay->GetDataSegment(offset)) != null; offset += segment->Length)
        {
            if (segment->dataLength != directorUpdateLength || *(ushort*)segment->Data != directorUpdateCategory) continue;

            var update = *(uint*)(segment->Data + 8);
            var team = *(uint*)(segment->Data + 12);
            var value = *(uint*)(segment->Data + 16);

            if (update == overtimeUpdate && !overtime)
            {
                overtime = true;
                events.Add((segment->ms, "Overtime"));
            }

            if (team >= teamNames.Length) continue;

            if (update == teamProgressUpdate && value >= checkpointPosition && !reached[team])
            {
                reached[team] = true;
                events.Add((segment->ms, $"{teamNames[team]} reached 50%"));
            }
            else if (update == checkpointUpdate && value >= 100 && reached[team] && !broken[team])
            {
                broken[team] = true;
                events.Add((segment->ms, $"{teamNames[team]} broke 50%"));
            }
        }

        return events.OrderBy(e => e.Item1).ToList();
    }
}
