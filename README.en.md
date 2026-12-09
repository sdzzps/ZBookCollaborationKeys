# ZBook Collaboration Keys

[简体中文](README.md)

A small Windows utility that lets you use the built-in screen share, answer, and hang up keys on HP ZBook's and other HP laptops. Between calls, you can use the same keys to take screenshots and control media playback.

<img src="assets/collabKeys.png" width="240">

The original driver was only compatible with Lync and Skype for Business. This tool currently supports Zoom Meetings and WeChat. 

The utility runs in the background. Look for the icon with three white, green, and red keycaps in the Windows notification area.

## What the keys do

| When | Share key | Answer key | Hang up key |
| --- | --- | --- | --- |
| Everyday use | Open the Windows snipping overlay | Play or resume. If media is already playing, bring its window to the front | Pause. Press again to minimize that media's window |
| Incoming Zoom meeting invitation or WeChat call | Take a screenshot | Join or answer | Decline |
| In a Zoom meeting | Open the share picker or stop sharing your own screen | — | Leave the meeting |
| In a WeChat call | Take a screenshot | — | Hang up |

The keys keep their everyday functions while meeting apps are open and idle. When hosting a Zoom meeting, pressing the hang up key opens Zoom's own menu, where you can choose to leave or end the meeting.

The white light blinks while the snipping overlay is open. Press the share key again to take a full-screen screenshot. The white light stays on while you share your screen or a window in Zoom. The green light blinks quickly for an incoming call and stays on once the call connects.

For the media session selected by Windows, the green light blinks during background playback and the red light blinks when playback is paused or stopped. The media lights go out when you switch to the playback window.

## Supported devices and apps

- Tested on the **HP ZBook Studio x360 G5** running Windows 11.
- Supports **Zoom Meetings** and **WeChat for Windows**. Keep the original HP collaboration key components and HP CASL Framework installed.

## Run and exit

1. [Build from source](AGENTS.md#从源码构建) to produce `build/ZBookCollaborationKeys.exe`.
2. Double-click `ZBookCollaborationKeys.exe`. If the icon is in the notification area overflow, click the up arrow near the clock to find it.
3. Left-click or right-click the icon and choose **Exit**. The utility clears all three lights on exit. You can also run this command in PowerShell from the folder containing the EXE.

   ```powershell
   Start-Process .\ZBookCollaborationKeys.exe -ArgumentList '--stop' -Wait
   ```

If you force-end the process and a light stays on, start the utility again to clear the previous light state.

Logging is off by default. To troubleshoot, exit the running instance, then start it with `--log`. The utility writes logs next to the EXE and rotates them at about 1 MiB, keeping the current log and one previous copy.

## Start at sign-in

Keep the EXE in a permanent folder. Press **Win + R**, enter `shell:startup`, and create a shortcut to the EXE in the folder that opens. Delete the shortcut to turn off automatic startup.
