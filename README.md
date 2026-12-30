# Steam Immediate Updates

A Windows utility for reviewing Steam game update preferences across multiple local libraries. It can request immediate downloads for scheduled patches and set a separate preference for future updates.

Its written in C# with a little help from Astra - works like a dream - it can update steam game settings to "Immediate Update" for over 500 games in just a few seconds - very nifty indeed. No more scheduled game updates...Steam management is going to love this.

The executable is not signed, so if you download the file it will have to be approved for use via the browser and/or Windows Defender Protection History if it gets quarantined.

## What the tool does

| Action | Effect |
| --- | --- |
| Rescan | Reads the local Steam libraries and previews eligible games. |
| Start scheduled updates | After confirmation, asks Steam to exit if it is running, changes the saved queue for eligible games, then opens Steam Downloads. This can temporarily interrupt active downloads. |
| Apply to games | Changes the selected games' future update preference to **Immediately download updates** while Steam is closed. Games installed later require another scan. |
| Restore backup | Restores previously saved preferences where the game is still set to immediate updates. This does not cancel downloads or restore the old queue. |

The tool is independent of Valve. Steam manages the actual downloads. Its client updates can change the file formats and behavior this utility relies on.

## What to review

[SteamImmediateUpdates.cs](SteamImmediateUpdates.cs) contains the Windows Forms interface and the file operations. It targets .NET Framework 4.8 and Steam's version 42 app information files.

- `SteamFiles.Scan` reads Steam's library configuration, app information and installed game manifests. Demos are optional. Non-game apps and incomplete installations are skipped.
- `SteamFiles.Apply` saves the old preferences and edits `AutoUpdateBehavior`. It checks that Steam is closed and verifies the edits.
- `SteamFiles.QueueNow` modifies `ScheduledAutoUpdate` and `DownloadType` for eligible pending updates. It records the old values separately. Queue records are for troubleshooting and cannot be restored through the preferences dialog.
- `SteamFiles.Launch` requests a normal Steam shutdown or opens Downloads. `QueueWatch` reads new entries in Steam's local content log for up to two minutes to look for confirmation.

The **Steam update backups** folder can reveal which games are installed. Keep backups, Steam manifests, account details and raw logs out of commits and public issue reports.

## Verification status

Tests on copied manifests covered preference changes, restoration, rescanning after an installation, handling locked files, and a simulated batch of 35 scheduled updates. A live end-to-end test of the queue action with pending updates is still outstanding. The detection on the Windows executable also needs independent review.

## References

- [Steam Support on managing downloads and updates](https://help.steampowered.com/en/faqs/view/71AB-698D-57EB-178C)
- [Steam app information format documented by xPaw](https://github.com/xPaw/SteamAppInfo)
- [Microsoft Security Intelligence file review](https://www.microsoft.com/en-us/wdsi/filesubmission?persona=SoftwareDeveloper)
