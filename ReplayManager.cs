using System;
using System.IO;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Hypostasis.Game.Structures;

namespace ARealmRecorded;

public static unsafe class ReplayManager
{
    private static FFXIVReplay* loadedReplay;
    private static byte quickLoadChapter;
    private static byte seekingChapter;
    private static uint seekingOffset;
    private static uint? seekingMS;

    private const int reloadDelayMS = 300; // Wait for more clicks before reloading the arena
    private static (uint start, uint end) skipRange;
    private static uint? skipMS;
    private static long lastSkip;
    private static bool pauseAfterSeek;

    public static bool IsCrystallineConflict => loadedReplay != null && Common.ContentsReplayModule->InPlayback && Game.IsCrystallineConflict(Common.ContentsReplayModule->replayHeader.contentID);

    private static readonly AsmPatch removeProcessingLimitPatch = new("41 FF C7 48 39 43 38", [ 0x90, 0x90, 0x90 ], true);
    private static readonly AsmPatch removeProcessingLimitPatch2 = new("0F 87 ?? ?? ?? ?? 48 8B 0D ?? ?? ?? ?? 33 F6", [ 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 ]);
    private static readonly AsmPatch forceFastForwardPatch = new("0F 83 ?? ?? ?? ?? 41 0F B7 46 02 4D 8D 46 0C", [ 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 ]);

    public static void PlaybackUpdate(ContentsReplayModule* contentsReplayModule)
    {
        if (loadedReplay == null) return;

        contentsReplayModule->dataLoadType = 0;
        contentsReplayModule->dataOffset = 0;

        if (ReplayRewind.Update(contentsReplayModule, loadedReplay) is { } reloadMS)
            SeekToTime(reloadMS, true);

        UpdateSkip(contentsReplayModule);

        if (quickLoadChapter < 2) return;

        var seekedTime = contentsReplayModule->chapters[seekingChapter]->ms;
        if (seekedTime > contentsReplayModule->seek.ToMilliseconds()) return;

        DoQuickLoad();
    }

    public static FFXIVReplay.DataSegment* GetReplayDataSegment(ContentsReplayModule* contentsReplayModule)
    {
        if (loadedReplay == null) return null;

        // Needs to be here to prevent infinite looping
        if (seekingOffset > 0 && seekingOffset <= contentsReplayModule->overallDataOffset)
        {
            forceFastForwardPatch.Disable();
            seekingOffset = 0;
        }

        // Absurdly hacky, but it works
        if (ARealmRecorded.Config.MaxSeekDelta <= 100 || contentsReplayModule->seekDelta >= ARealmRecorded.Config.MaxSeekDelta)
            removeProcessingLimitPatch2.Disable();
        else
            removeProcessingLimitPatch2.Enable();

        return loadedReplay->GetDataSegment((uint)contentsReplayModule->overallDataOffset);
    }

    public static void OnSetChapter(ContentsReplayModule* contentsReplayModule, byte chapter)
    {
        if (!ARealmRecorded.Config.EnableQuickLoad || IsCrystallineConflict || chapter <= 0 || contentsReplayModule->chapters.length < 2 || contentsReplayModule->GetCurrentChapter() + 1 == chapter) return;
        quickLoadChapter = chapter;
        seekingChapter = 0;
        DoQuickLoad();
    }

    public static bool LoadReplay(int slot) => LoadReplay(Path.Combine(Game.replayFolder, Game.GetReplaySlotName(slot)));

    public static bool LoadReplay(string path)
    {
        var newReplay = Game.ReadReplay(path);
        if (newReplay == null) return false;

        if (loadedReplay != null)
            Marshal.FreeHGlobal((nint)loadedReplay);

        loadedReplay = newReplay;
        ReplayRewind.Cancel();
        CancelSkip();

        ReplayEvents.Clear();
        ReplayNames.Clear();
        ReplayHotbars.Clear();
        if (Game.IsCrystallineConflict(loadedReplay->header.contentID))
        {
            ReplayEvents.Load(loadedReplay);
            ReplayNames.Load(loadedReplay);
            ReplayHotbars.Load(loadedReplay);
        }

        Common.ContentsReplayModule->replayHeader = loadedReplay->header;
        Common.ContentsReplayModule->chapters = loadedReplay->chapters;
        Common.ContentsReplayModule->dataLoadType = 0;

        ARealmRecorded.Config.LastLoadedReplay = path;
        return true;
    }

    public static bool UnloadReplay()
    {
        if (loadedReplay == null) return false;
        Marshal.FreeHGlobal((nint)loadedReplay);
        loadedReplay = null;
        CancelSkip();
        ReplayEvents.Clear();
        ReplayNames.Clear();
        ReplayHotbars.Clear();
        return true;
    }

    public static void JumpToChapter(byte chapter)
    {
        var jumpChapter = Common.ContentsReplayModule->chapters[chapter];
        if (jumpChapter == null) return;
        Common.ContentsReplayModule->overallDataOffset = jumpChapter->offset;
        Common.ContentsReplayModule->seek = jumpChapter->ms / 1000f;
    }

    public static void JumpToTime(uint ms)
    {
        var segment = loadedReplay->FindNextDataSegment(ms, out var offset);
        if (segment == null) return;
        Common.ContentsReplayModule->overallDataOffset = offset;
        Common.ContentsReplayModule->seek = segment->ms / 1000f;
    }

    public static void JumpToTimeBeforeChapter(byte chapter, uint ms)
    {
        var jumpChapter = Common.ContentsReplayModule->chapters[chapter];
        if (jumpChapter == null) return;
        JumpToTime(jumpChapter->ms > ms ? jumpChapter->ms - ms : 0);
    }

    // The time bar's range
    private static (uint, uint) GetTimeRange()
    {
        const int restartDelayMS = 12_000;
        var chapters = &Common.ContentsReplayModule->chapters;
        var start = (*chapters)[Common.ContentsReplayModule->FindPreviousChapterType(2)]->ms;
        var next = (*chapters)[Common.ContentsReplayModule->FindNextChapterType(2)]->ms;
        var end = next > start ? next : Common.ContentsReplayModule->replayHeader.totalMS;
        return (start, Math.Max(end, start + restartDelayMS) - restartDelayMS);
    }

    // Skips that are pressed quickly add up
    public static void Skip(int ms)
    {
        if (loadedReplay == null) return;

        long current;
        if (skipMS != null)
        {
            current = skipMS.Value;
        }
        else if (seekingMS != null)
        {
            current = seekingMS.Value;
        }
        else
        {
            if (Common.ContentsReplayModule->IsLoadingChapter) return;
            current = Common.ContentsReplayModule->seek.ToMilliseconds();
            skipRange = GetTimeRange();
        }

        var target = Math.Clamp(current + ms, skipRange.start, skipRange.end);
        if (ms > 0 ? target <= current : target >= current) return;

        skipMS = (uint)target;
        lastSkip = Environment.TickCount64;
    }

    private static void UpdateSkip(ContentsReplayModule* contentsReplayModule)
    {
        if (contentsReplayModule->IsLoadingChapter || ReplayRewind.IsPending || quickLoadChapter >= 2) return;

        seekingMS = null;

        if (pauseAfterSeek)
        {
            pauseAfterSeek = false;
            contentsReplayModule->playbackControls |= 8;
        }

        if (skipMS is not { } ms) return;

        var isReload = ms < contentsReplayModule->seek.ToMilliseconds() && !IsCrystallineConflict;
        if (isReload && Environment.TickCount64 - lastSkip < reloadDelayMS) return;

        skipMS = null;
        var wasPaused = contentsReplayModule->IsPaused;
        SeekToTime(ms);
        pauseAfterSeek = wasPaused; // Seeking resumes playback
    }

    private static void CancelSkip()
    {
        seekingMS = null;
        skipMS = null;
        pauseAfterSeek = false;
    }

    public static bool SeekToChapter(int chapter)
    {
        if (Common.ContentsReplayModule->IsLoadingChapter || ReplayRewind.IsPending || chapter < 0 || chapter >= Common.ContentsReplayModule->chapters.length) return false;

        CancelSkip();
        Common.ContentsReplayModule->playbackControls &= unchecked((byte)~8); // The game resumes playback here too
        SeekToTime(Common.ContentsReplayModule->chapters[chapter]->ms + 10); // Rounding down would count as the chapter before it
        return true;
    }

    public static bool SeekToNextChapter() => SeekToChapter(Common.ContentsReplayModule->GetCurrentChapter() + 1);

    // Same as the game, goes to the start of the current chapter if it has played for 5 seconds
    public static bool SeekToPreviousChapter()
    {
        var chapters = &Common.ContentsReplayModule->chapters;
        int chapter = Common.ContentsReplayModule->GetCurrentChapter();
        var chapterMS = (*chapters)[chapter]->ms;
        if (Common.ContentsReplayModule->seek.ToMilliseconds() - (int)chapterMS < 5_000)
        {
            while (chapter > 0 && (*chapters)[chapter]->ms == chapterMS)
                chapter--;
        }
        return SeekToChapter(chapter);
    }

    public static void SeekToTime(uint ms, bool reload = false)
    {
        if (Common.ContentsReplayModule->IsLoadingChapter || ReplayRewind.IsPending) return;

        skipRange = GetTimeRange();

        if (!reload && ms < Common.ContentsReplayModule->seek.ToMilliseconds() && IsCrystallineConflict)
        {
            ReplayRewind.Request(ms);
            return;
        }

        var prevChapter = Common.ContentsReplayModule->chapters.FindPreviousChapterFromTime(ms);
        var segment = loadedReplay->FindNextDataSegment(ms, out var offset);
        if (segment == null) return;

        seekingMS = ms;
        seekingOffset = offset;
        forceFastForwardPatch.Enable();

        if (IsCrystallineConflict)
        {
            // The added events aren't places the arena can be loaded from
            if (reload)
                ContentsReplayModule.setChapter.Original(Common.ContentsReplayModule, 0);
            else
                ContentsReplayModule.onSetChapter.Original(Common.ContentsReplayModule, 0);
            return;
        }

        if (Common.ContentsReplayModule->seek.ToMilliseconds() < segment->ms && prevChapter == Common.ContentsReplayModule->GetCurrentChapter())
            ContentsReplayModule.onSetChapter.Original(Common.ContentsReplayModule, prevChapter);
        else
            Common.ContentsReplayModule->SetChapter(prevChapter);
    }

    public static void ReplaySection(byte from, byte to)
    {
        if (from != 0 && Common.ContentsReplayModule->overallDataOffset < Common.ContentsReplayModule->chapters[from]->offset)
            JumpToChapter(from);

        seekingChapter = to;
        if (seekingChapter >= quickLoadChapter)
            quickLoadChapter = 0;
    }

    public static void DoQuickLoad()
    {
        if (seekingChapter == 0)
        {
            ReplaySection(0, 1);
            return;
        }

        var nextEvent = Common.ContentsReplayModule->chapters.FindNextChapterType(seekingChapter, 4);
        if (nextEvent != 0 && nextEvent < quickLoadChapter - 1)
        {
            var nextCountdown = Common.ContentsReplayModule->chapters.FindNextChapterType(nextEvent, 1);
            if (nextCountdown == 0 || nextCountdown > nextEvent + 2)
                nextCountdown = (byte)(nextEvent + 2);
            ReplaySection(nextEvent, nextCountdown);
            return;
        }

        for (int i = 0; i < 100; i++)
        {
            var o = CharacterManager.Instance()->BattleCharas[i].Value;
            if (o != null && o->Character.GameObject.GetObjectKind() == ObjectKind.BattleNpc)
                Game.DeleteCharacterAtIndex(i);
        }

        JumpToTimeBeforeChapter(Common.ContentsReplayModule->chapters.FindPreviousChapterType(quickLoadChapter, 2), 15_000);
        ReplaySection(0, quickLoadChapter);
    }

    public static void Dispose()
    {
        ReplayEvents.Clear();
        ReplayHotbars.Clear();
        if (loadedReplay == null) return;

        if (Common.ContentsReplayModule->InPlayback)
        {
            Common.ContentsReplayModule->playbackControls |= 8; // Pause
            DalamudApi.PrintError("Plugin was unloaded, playback will be broken if the plugin or replay is not reloaded.");
        }

        Marshal.FreeHGlobal((nint)loadedReplay);
        loadedReplay = null;
    }
}