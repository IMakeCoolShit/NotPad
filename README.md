<p align="center">
  <img src="https://imakecoolshit.github.io/NotPad/img/logo.png" width="96" alt="NotPad logo">
</p>

<h1 align="center">NotPad</h1>

<p align="center">
  <b>Not another notepad.</b><br>
  Notes, todos, screenshots and screen recording in one fast, local app.
</p>

<p align="center">
  <a href="https://github.com/IMakeCoolShit/NotPad/releases/latest"><b>Download</b></a> ·
  <a href="https://imakecoolshit.github.io/NotPad/"><b>Website and demo video</b></a> ·
  Windows and Linux · Free and open source (GPL-3.0)
</p>

<p align="center">
  <a href="https://imakecoolshit.github.io/NotPad/"><img src="https://imakecoolshit.github.io/NotPad/img/og.jpg" alt="NotPad: notes, screenshots, screen recorder and video editor in one free app"></a>
</p>

NotPad is a tabbed text and code editor where every tab is a note that is kept for good. Each note
can carry screenshots and screen recordings, which you take from any application with a global
shortcut, mark up, and link to from the text, down to the second. Everything stays on your PC:
no account, no cloud.

## Features

- **Screenshots and screen recording from any app.** `Ctrl+Shift+1` takes a screenshot of a region,
  `Ctrl+Shift+2` starts and stops a recording. NotPad just has to be running: its window can be
  hidden in the tray, minimised or behind other apps. The capture lands in your current note.
- **Quick notes.** `Ctrl+Shift+3` opens a small box over whatever you're doing. Type, drag a
  screenshot or recording in, press Enter. Jots go to your Inbox note, onto any note you pick, or wait as
  cards beside the open note until you drag them into the text.
- **Mark up screenshots.** Arrow, box, oval, pen, highlighter, text, and **Blur out** for card numbers
  and passwords. The untouched original is kept, and **Revert to original** brings it back.
- **Links to the moment.** Drag an attachment into the text and it becomes a link like
  `[Recording1]`. Write `[Recording1 @ 01:42]` and clicking it opens the recording at 1:42.
- **Copy all.** Puts every attachment of a note on the clipboard as files, ready to paste into a
  folder, an email or a ticket.
- **Todos in your text.** `Ctrl+Enter` makes a line a todo and ticks it off. `Ctrl+Shift+L` shows
  the note's todos in a panel.
- **Version history.** Notes save as you type, and earlier versions are kept automatically.
  `Ctrl+Shift+H` shows them with a line-by-line diff, and restores any of them.
- **Find anything.** `Ctrl+P` jumps to any note by title or text. Find and replace supports whole
  words and regular expressions.
- **A real editor.** Tabs, syntax highlighting, line numbers, folding, spell check, templates
  and a daily note. Files of any size open, streamed from disk.
- **Folders and folder sync.** Group notes into folders, and optionally mirror every note as a
  Markdown file into a folder of your choice, such as OneDrive or Dropbox. Edits you make to those files come back into the notes.

## Install

Download the latest release from the [Releases page](https://github.com/IMakeCoolShit/NotPad/releases/latest).

| System | File |
|---|---|
| Windows 10/11 | `NotPad-<version>-setup.exe` |
| Debian, Ubuntu | `notpad_<version>_amd64.deb` |
| Other Linux (x64) | `notpad-<version>-linux-x64.tar.gz`: extract it, then run `./install.sh` in the `notpad-<version>` folder |

Everything needed is included, ffmpeg for recording too. The installer is not code-signed yet, so
Windows SmartScreen may warn the first time: choose **More info > Run anyway**.

Recordings are H.264 MP4. On Linux the .deb pulls in `gstreamer1.0-libav` so the desktop's own video player
can play them; with the .tar.gz, install it yourself if your player asks for an H.264 decoder.

## Shortcuts

| Action | Shortcut |
|---|---|
| Screenshot (system-wide) | `Ctrl+Shift+1` |
| Start / stop recording (system-wide) | `Ctrl+Shift+2` |
| Quick note (system-wide) | `Ctrl+Shift+3` |
| New note | `Ctrl+N` |
| Go to a note | `Ctrl+P` |
| Make a line a todo / tick it | `Ctrl+Enter` |
| Todos panel | `Ctrl+Shift+L` |
| Version history | `Ctrl+Shift+H` |
| Today's note | `Ctrl+Shift+D` |
| Side panel / right panel | `F9` / `F10` |

The full list is in the app's menus. On Wayland, applications can't register system-wide shortcuts;
bind `notpad --quick-note` in your desktop's keyboard settings instead.

## Your data

Notes and attachments live in one folder, and uninstalling leaves it in place. By default:

| System | Folder |
|---|---|
| Windows | `%APPDATA%\NotPad\` |
| Linux | `$XDG_DATA_HOME/notpad/`, or `~/.local/share/notpad/` |

Notes and screenshots are stored unencrypted, like in any other notes app. Keep that in mind when a
screenshot shows a password.

## Build from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```
git clone https://github.com/IMakeCoolShit/NotPad
cd NotPad
dotnet run --project src/NotPad
```

Run the tests with `dotnet test tests/NotPad.Tests`. The installers are built by
`build/build-windows.ps1` and `build/build-linux.sh`, and by GitHub Actions for every release.

## License

[GPL-3.0](LICENSE). The Windows and Linux packages bundle ffmpeg, which is GPL-licensed as well.
