# Widget for Windows: speaking into any Windows program

Built 2026-10-23 at the owner's request (desktop Outlook, Word, Teams…). **Owner confirmed it works on real Azure in desktop Outlook and WhatsApp (2026-10-23)**, with Microsoft sign-in and a spoken correction. The first build crashed at start (fixed). Not yet tried: Word, Teams, Fix grammar, replacing selected text, password boxes. If it stops at start, it shows a message and writes the detail to `%LOCALAPPDATA%\VerbaFlow\Widget\widget-errors.txt`.

## Install from a download (for anyone, no VerbaFlow code or .NET needed)
1. Download **VerbaFlow-Widget-Windows.exe** from the VerbaFlow repository's Releases page (**VerbaFlow Widget for Windows (newest)**). It is built by the GitHub workflow **Windows Widget** on every change to the Widget.
2. Open it. Windows may say it protected the computer (the file has no publisher signature yet): click **More info**, then **Run anyway**.
3. It asks to install, copies itself to `%LOCALAPPDATA%\VerbaFlow\Widget\app` (no administrator rights), adds **VerbaFlow Widget** to the Start menu and starts. The downloaded file can then be deleted. Opening a newer download the same way updates it.
4. In the settings that open, type the VerbaFlow address you were given (it must be reachable from that computer: `http://localhost:5044` only works on the computer running VerbaFlow), then sign in.

To remove it: right-click the icon › **Quit the Widget**, then delete the folder `%LOCALAPPDATA%\VerbaFlow\Widget` and the Start menu entry.

## Install from the code (owner's computer; again to update)
1. Microsoft sign-in only: add the `http://localhost` redirect once (`entra-sign-in-setup.md`, step 9).
2. In the VerbaFlow folder, double-click **`widget-windows.cmd`** (or run it from a Command Prompt). It builds the Widget into `%LOCALAPPDATA%\VerbaFlow\Widget\app`, adds **VerbaFlow Widget** to the Start menu and starts it. It needs the .NET 10 SDK (already there for VerbaFlow).
3. The settings window opens the first time: check the VerbaFlow address (`http://localhost:5044` on the owner's computer; VerbaFlow must be running), **Save and check**, then **Sign in with Microsoft** (the browser opens Microsoft's page), choose the language, and tick **Start the Widget when I sign in to Windows** if wanted.

The settings open again from the VerbaFlow icon near the clock (click it, or right-click › **Settings and sign-in…**). Right-click › **Quit the Widget** closes it.

## Using it
- Click where the words should go in any program, press **Alt+Shift+D** and speak. (The shortcut can be changed in the settings, see below.)
- **Red** panel beside the cursor: listening; words appear live (grey while still being heard). The program keeps the cursor. Press **Alt+Shift+D** again or **Stop**.
- **Amber**: the words in an editable box; **Accept** (Ctrl+Enter), **Speak more**, **Fix grammar** / **Undo fix**, **Cancel** (Escape).
- On Accept the panel closes and the words are pasted where the cursor was, as plain text (they take the formatting of that place, like Word's "Keep text only"). A space is added before them when the program tells Windows what is before the cursor and it is not a space.
- Select text first, then press Alt+Shift+D, to replace it: the selected words appear in the panel, and Accept replaces them.
- Spoken commands, saved text, custom vocabulary, lists and "scratch that" work as in the browser Widget (the same live session as Speech mode).
- New paragraphs: **Automatic** leaves an empty line between paragraphs everywhere except Word (whose paragraphs have their own space); the settings can say always or never.
- In **Chrome and Edge**, Alt+Shift+D is passed to the browser Widget (it knows the website, and blocks are per website). Untick this in the settings to use the Windows Widget there too.
- Never offered in password boxes, when the program tells Windows it is one (UI Automation `IsPassword`).

## How the words get in
Usually the Widget puts the text on the clipboard, presses Ctrl+V in the program, and a second later puts back what was on the clipboard (text, formatted text, pictures and files). The Widget's text is marked so that Windows keeps it out of clipboard history and the cloud clipboard. If the program's window has closed by then, the words are left on the clipboard and a note says to paste them.

That works in any program you can type in. Where it does not, the amber panel has a line under the words, **Into <program>: Paste (Ctrl+V) ▾**; click it and choose another way. The choice is remembered for that program (by its file name) and listed in the settings under **Programs with their own way**, where **Back to the usual way** forgets it.
- **Paste (Ctrl+V)**: the usual way.
- **Paste with Shift+Insert**: older programs and terminals. PuTTY, KiTTY, MobaXterm and mintty use this unless changed.
- **Type the letters**: the Widget types each character as a keyboard would (any language; a new line presses Enter). Use it for remote desktops and virtual machines, where a paste would use this computer's clipboard. Remote Desktop (`mstsc.exe`, `msrdc.exe`), Hyper-V, Citrix, VMware, VirtualBox, VNC, AnyDesk and TeamViewer use this unless changed. Careful in chat programs: Enter may send the message.
- **Only copy (I paste myself)**: the words are copied and a note says to paste them.

Two cases are found by the Widget itself, and the words are copied with a note instead of being lost:
- **A program run as administrator**: Windows does not let an ordinary program type into it. (Starting the Widget as administrator too would get round this; not recommended.)
- **A box that says it cannot be typed in** (UI Automation `ValuePattern.IsReadOnly`). Programs that say nothing are tried as usual.

## Keyboard shortcut
Settings → **Keyboard shortcut**: hold Alt+Shift, Ctrl+Shift, Ctrl+Alt+Shift, Win+Alt, Win+Shift or Ctrl+Win, plus a letter, digit, F1 to F12 or Space. Ctrl+Alt alone is not offered (it is AltGr on many keyboards, used for letters such as é or €). If another program already has the chosen shortcut, the settings say so and the old one keeps working. In Chrome and Edge the browser Widget keeps its own Alt+Shift+D.

## Hands-free (no keyboard or mouse)

For people who cannot use their hands, or not easily. Tick **Hands-free** in the settings (or choose **Hands-free** in the icon's menu). The Widget then listens all the time, but only for its own commands, using Windows' own speech recognition on this computer: nothing is sent to VerbaFlow or Azure, and it costs nothing, until you dictate. Commands are in English. Windows needs English speech recognition (Settings › Time & language › Language & region, English (United Kingdom) with Speech recognition); the Widget says so if it is missing.

| Say | What happens |
|---|---|
| VerbaFlow, dictate | Starts dictating where the cursor is (in Chrome and Edge too, with this Widget) |
| stop dictating (at the end) | Finishes; the words are not kept |
| accept / speak more / fix grammar / undo fix / cancel | While checking the words |
| VerbaFlow, switch to Outlook (or "go to …") | Brings that open program to the front |
| VerbaFlow, open Excel | Starts a program from the Start menu |
| VerbaFlow, next cell / previous cell / down / up / left / right | Moves between cells (Tab, Shift+Tab, arrows) |
| VerbaFlow, go to cell B5 | Excel's Go To (Ctrl+G), the address, Enter |
| VerbaFlow, press enter / tab / escape / backspace / delete | Presses that key |
| VerbaFlow, new document (or open a blank document) | Starts a new blank document, email or spreadsheet in the program in front (Ctrl+N), for example from Word's start screen |
| VerbaFlow, open budget (or "open the document budget") | Opens a saved document in its own program (Word, Excel, PowerPoint, PDF reader…). "open X" tries a program first, then a document |
| VerbaFlow, attach budget (or "attach budget and invoice") | Pastes those documents into the program in front, as attachments: an email being written in Outlook, a WhatsApp chat (then say "VerbaFlow, press enter" to send). Up to five at once |

Saved documents are found by file name (the type left off, so "Budget_2025-final.xlsx" is "budget 2025 final"; saying the start of the name, or a few of its words, is enough; the newest one wins) among Windows' recently used files and those in Documents, Desktop, Downloads and OneDrive, three folders deep, looked at again every two minutes. The 400 newest names are listened for. Attaching uses the clipboard (put back after 2 seconds), as copying files in File Explorer and pasting would; a program that does not take pasted files (some websites) gets nothing. In Excel, each line of the words goes into the cell below, so no empty line is left between paragraphs. Program names come from the open windows and the Start menu (store apps in the Start menu's "All apps" list without a shortcut file cannot be opened by voice yet). **Not yet tried on a real computer.**

## What is kept
Nothing the person said. Exactly as for the browser Widget: VerbaFlow keeps the facts of each use (`doc_widget_sessions`, audit `widget.*`), with the program's file name (for example `outlook.exe`, `winword.exe`, `olk.exe` for the new Outlook, `ms-teams.exe`) as the site and "Windows program" as the device. An administrator can switch the Widget off in a program by adding its file name (for example `teams.exe`) to the list on the Widget page. On the computer: the settings in `%APPDATA%\VerbaFlow\Widget\settings.json` (address, test user, language, choices; no keys) and the Microsoft sign-in in `%LOCALAPPDATA%\VerbaFlow\Widget\signin.cache`, protected by Windows for that person only.

## For whoever looks after it
- `widget/windows/VerbaFlow.Widget.Core` (net10.0, no Windows parts, tested in `tests/VerbaFlow.Tests/WidgetWindows`): `WidgetSettings` (with `Shortcut` and `InsertMethods`), `Insertion` (ways, usual way per program, `Shortcut` rules), `VerbaFlowClient` (the same calls as the extension: `/api/sign-in`, `/api/widget/*`, `/api/live/{id}/ticket`, `/api/languages`, `/api/me`), `LiveListener` (WebSocket `/api/live/{id}/socket`, 16 kHz 16-bit mono PCM; sound kept in memory while listening and sent again from `finalToMs` after a lost connection, retrying after 1, 2, 4, 8, then every 10 s; `{"type":"end"}` to finish, 15 s to give up), `DictationText` (paragraphs and list markers as `content.js`, joining, spacing, paste text).
- `widget/windows/VerbaFlow.Widget` (net10.0-windows, WinForms, UI Automation from WPF): `TrayApp` (tray icon, `RegisterHotKey` with the chosen shortcut, browsers forwarded with Alt+Shift+D), `FocusTarget` (foreground window, program, caret by `GetGUIThreadInfo` or the focused element's box, password, read-only, selection and the character before the cursor by UI Automation, given at most 1.5 s; administrator programs by `TokenElevation`), `DictationPanel`, `WidgetController` (one dictation at a time; nothing kept after Accept or Cancel), `Microphone` (NAudio.WinMM 2.2.1, MIT; Windows' default recording device at 16 kHz mono), `Inserter` (clipboard paste by Ctrl+V or Shift+Insert with `ExcludeClipboardContentFromMonitorProcessing` and `CanIncludeInClipboardHistory`=0, or typing by `SendInput` `KEYEVENTF_UNICODE` in batches of 20 characters, or copy only), `WindowsSignIn` (MSAL.NET 4.90.1 with Microsoft.Identity.Client.Extensions.Msal, MIT; system browser, `http://localhost` redirect; test user from the settings when VerbaFlow allows test users and nobody signed in), `SettingsForm` (start with Windows = `HKCU\...\Run`).
- One copy per Windows user (a named mutex). Framework-dependent build for the computer's own processor.

## Not built
A microphone picker (it uses Windows' default recording device), a sound level meter, a signed installer, admin-pushed install, noticing by itself that a paste did not land.

Google and other personal accounts: **Sign in through the VerbaFlow website** in the settings (see "Personal accounts" in `widget.md`).
