# A Realm Recorded PvP

A fork of [A Realm Recorded](https://github.com/UnknownX7/ARealmRecorded) by UnknownX that also records Crystalline Conflict with the game's duty recorder: casual, ranked and custom matches. Frontline and Rival Wings are not recorded. Everything else is the same as the original.

## Install
1. In game, open `/xlsettings` and go to the **Experimental** tab.
2. Under **Custom Plugin Repositories**, paste this into the empty box, click **+**, then save:
   ```
   https://raw.githubusercontent.com/Originaljsx/ARealmRecorded/master/repo.json
   ```
3. Open `/xlplugins`, search for **A Realm Recorded PvP** and install it.

Turn off the original first, the two can't run together. They use the same `replay` folder, so older recordings stay in the list.

## Playing recordings
Recordings are played from the Duty Recorder window and stop working after a game update.

## Releasing
Raise the version in `ARealmRecorded.csproj`, build in Release, copy `bin/Release/ARealmRecordedPvP/latest.zip` to `dist/` and update `AssemblyVersion` and `LastUpdate` in `repo.json`.
