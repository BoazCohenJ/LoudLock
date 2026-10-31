<p align="center"><img src="assets/icon-512.png" width="96" alt="LoudLock icon"></p>

<h1 align="center">LoudLock</h1>

<p align="center"><b>Stop Windows from jumping to 100% volume. LoudLock undoes sudden rises you didn't make, caps loudness per device, locks your mic level, and puts every app back at the volume you gave it.</b></p>

<p align="center">
  <a href="https://github.com/BoazCohenJ/LoudLock/releases/latest/download/LoudLock.exe"><b>⬇ Download LoudLock.exe</b></a> ·
  <a href="https://boazcohenj.github.io/LoudLock/">Website</a> ·
  <a href="#how-it-tells-you-from-a-program">How it decides</a> ·
  <a href="#faq">FAQ</a>
</p>

You're at 20% with headphones on, and suddenly it's 100%. A Bluetooth headset reconnects at full volume, a driver resets after an update, a game or a browser tab sets its own volume to max, or System sounds creeps back to 100 every time you restart. Windows has no setting to stop any of it, and no maximum volume either.

LoudLock is a small tray app that watches every output device, microphone and app through Windows' own audio API and steps in within milliseconds:

![LoudLock devices tab](assets/screenshot-devices.png)

## Features

- **Undoes volume jumps.** When a device or app rises by more than 25 points (you can change that) and nothing suggests you did it, the level goes straight back. Rises you make with a slider, the volume keys, the taskbar or the Volume mixer are left alone. If LoudLock got it wrong, click the notification to allow it.
- **A highest volume per device.** Cap your headphones at 60% and keep the speakers free. The cap applies to everything, you included, so it's also a simple way to protect a kid's ears.
- **Mic lock.** Hold a microphone at an exact level, so Discord, Teams, Zoom or a game can't keep turning it down (or up) with automatic gain.
- **Apps keep their volume.** LoudLock remembers the level you last gave each app and puts it back when the app starts, so Spotify, Discord, a game or System sounds don't come back at 100%.
- **Reconnected devices come back quiet.** When headphones reconnect louder than you left them, they're turned back down. LoudLock never turns a device *up* on its own.
- **Says what was going on.** Each correction is logged with the app in front and whatever connected or started playing in the 5 seconds before ("0.3 s after Headphones connected"). Windows doesn't record which program changed a volume, so this is a lead, not proof.
- **Built-in self-test.** *Run self-test* mutes your default output, fakes a program forcing 100%, a level over a limit and an app restarting at 100%, checks each one is undone, then puts your volume back.
- **One small exe.** No installer, no driver, no account, nothing injected into other programs, nothing sent anywhere. It runs on the .NET Framework 4.8 that ships with Windows 10 and 11. MIT licensed.

## Install

1. Download [`LoudLock.exe`](https://github.com/BoazCohenJ/LoudLock/releases/latest/download/LoudLock.exe) from the [latest release](https://github.com/BoazCohenJ/LoudLock/releases/latest).
2. Put it somewhere permanent (for example `%LOCALAPPDATA%\LoudLock\`) and run it. It starts with Windows from then on, since it can only catch a jump while it's running. You can turn that off in the tray menu.
3. Jump protection and app memory work right away. Click the tray icon to set a highest volume or a mic lock.

The exe isn't code-signed yet, so SmartScreen may show "Windows protected your PC". Click **More info → Run anyway**, or build it yourself (below). Release builds are compiled by [GitHub Actions](.github/workflows/build.yml) from the tagged source and come with a SHA-256 checksum.

![LoudLock apps tab](assets/screenshot-apps.png)

## How it tells you from a program

Windows reports every volume change, but not who made it. LoudLock counts a change as **yours** when, at that moment:

- a mouse button is held down (you're dragging or clicking a slider), or a volume key is pressed, or
- a volume control is in front: the taskbar, the Volume mixer, Sound settings, EarTrumpet, or LoudLock's own window.

Anything else is treated as a program. A program's change is only undone when it's a **rise bigger than the jump size** (25 points by default). Drops are never undone, and neither are small rises, so apps that nudge their volume keep working.

| Rule | What it does | Applies to you too? |
|---|---|---|
| Undo jumps (on for outputs and apps) | A rise of more than the jump size that you didn't make goes back to where it was | No |
| Highest volume | The level can't go above it | Yes |
| Lock at | The level is held exactly | Yes |
| Put back when it starts (on for apps) | An app goes back to its remembered level when it starts playing | No: your last change is what it remembers |
| Reconnect (outputs) | A device that reconnects louder than you left it is turned back down, never up | No |

When a driver keeps forcing a level many times a second, LoudLock still corrects every time but logs one summary line instead of flooding the list.

## FAQ

**Will it fight me?**
Not if it can tell it's you (above). If it does undo something you meant, click the notification, use *Allow the last undone jump* in the tray menu, or drag the slider instead of clicking far up the track. You can also raise the jump size or turn *Undo jumps* off per device or app.

**Can it limit loudness in decibels, like a compressor?**
No. LoudLock controls the volume sliders, not the sound itself, so a loud scene in a film at 40% is still loud. For a true limiter, use [Equalizer APO](https://sourceforge.net/projects/equalizerapo/) with a limiter plugin. The two work fine together.

**Does it stop the jump before I hear it?**
It reacts to Windows' change notification, usually within a few milliseconds (the self-test prints the time). That's fast, but it's after the change, so a split second at the higher level is possible.

**Does it change other programs or need admin rights?**
No. It uses the same documented Core Audio interfaces as the Volume mixer, runs as you, and doesn't inject anything into other processes.

**Where are the settings?**
`%LOCALAPPDATA%\LoudLock\settings.ini` (plain text, one line per device and app) and `activity.log` next to it (the newest 2,000 entries).

**Why not Sound Lock, Volume Limiter or EarTrumpet?**
[Sound Lock](https://www.majorgeeks.com/files/details/sound_lock.html) is closed-source freeware whose last version, 1.3.2, was listed in 2012 for Windows XP to 8; it caps the volume. [Volume Limiter](https://sourceforge.net/projects/volumelimiter/) (last updated November 2016) locks a maximum, and its reviews mention the limit resetting to 100% after a restart. [EarTrumpet](https://github.com/File-New-Project/EarTrumpet) is an excellent volume mixer, but it doesn't lock or limit levels. Mic-only lockers such as [MicLockTray](https://github.com/dillacorn/MicLockTray) work well for microphones. LoudLock is the one that handles jumps, caps, mic locks and per-app memory together, and tells you what was happening each time.

## Command line

```
LoudLock.exe --self-test      fake the problems on your muted default output and check each is undone; exit code 0 = pass
LoudLock.exe --watch          print every volume change and whether it looked like you or a program; changes nothing
LoudLock.exe --list           list devices and playing apps with levels and rules; changes nothing
```

In PowerShell, pipe to `Out-Host` (for example `.\LoudLock.exe --self-test | Out-Host`) so the prompt waits for the output. If LoudLock is running in the tray, use *Run self-test* in its menu instead, which pauses protection during the test.

## Build from source

Needs the .NET SDK (6 or later) on Windows.

```
dotnet test tests/LoudLock.Tests
dotnet build src/LoudLock -c Release
```

The exe lands in `src/LoudLock/bin/Release/net48/`. The decisions (`Guard`) are separate from the Windows audio code (`AudioEngine`, `CoreAudio`) and covered by the unit tests.

## Why this exists

People have been asking how to stop this for a decade, and the usual answers are "reinstall the driver" or "edit the registry":

- Microsoft Q&A: [Windows 11 sets itself to max volume](https://learn.microsoft.com/en-us/answers/questions/4129005/windows-11-sets-itself-to-max-volume) (20+ people with the same question, no fix) and [How do I set a volume cap?](https://learn.microsoft.com/en-us/answers/a/6884534)
- Super User: [Windows 10 volume randomly jumps to 100%](https://superuser.com/questions/948602) (209k views), [Limit volume range Windows 10](https://superuser.com/questions/1266065) (38k views, no accepted answer), [Why is my microphone's volume level keep resetting?](https://superuser.com/questions/843481) (53k views, no accepted answer) and [How to prevent individual App Volume settings from going down?](https://superuser.com/questions/1715195) (no answers)
- Reddit: [Volume keeps auto-adjusting to 100%](https://www.reddit.com/r/WindowsHelp/comments/1m4rtc2/windows_11_volume_keeps_autoadjusting_to_100/) (2025), [randomly goes up to 100% and cannot be changed](https://www.reddit.com/r/techsupport/comments/1lulzd7/windows_volume_randomly_goes_up_to_100_and_cannot/) (2025), [System Sounds randomly resets to 100](https://www.reddit.com/r/techsupport/comments/13un8vm/windows_11_system_sounds_in_volume_mixer_randomly/), [When switching audio devices, volume jumps to 100](https://www.reddit.com/r/techsupport/comments/822vco/when_switching_audio_devices_volume_jumps_to_100/), [How do you prevent the input volume from going down?](https://www.reddit.com/r/Windows11/comments/1iqjkom/how_do_you_prevent_the_input_volume_from_going/)

## License

[MIT](LICENSE) © 2026 BoazCohenJ
