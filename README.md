# Onsay for Windows

The desktop app, in C# and WPF on .NET Framework 4.8, so it runs on Windows 7 SP1 and later, 32 and 64 bit. Started
2026-11-23 from the parts of the old app in `C:\xampp\htdocs\onsay-desktop` that were worth keeping: his character on
the taskbar and its docking, setting him up, and the task list.

## What it does

- **He sits on the taskbar** and watches your cursor, and can be dragged anywhere. Click him for the task list, which
  opens beside him, docks along the left, right or bottom of the screen, or sits in a normal window of its own.
  Alt+Shift+O stops whatever he is running,
  and anything Onsay is doing on this computer, until you send it something again.
- **Tasks are sessions.** Type at the bottom to start one. Open a task to see its whole conversation and add to it.
  Prompts sent while a task is working wait their turn. Each prompt is an event from `<device>/onsay` of context alone
  (the prompt, the Windows version and the local time), which Onsay sends to its agent, in the same task on Onsay as the task's first prompt, so Onsay reads the conversation so far.
- **He can ask you something, and never waits for you.** A question appears under the task with a button for each
  answer, and you can type your own instead. Nothing is blocked while it sits there, and if you leave it alone Onsay
  carries on with the answer it said it would take. Talking to you is an ability like any other, the place `chat`, so
  anything on the computer can show you something or ask you something.
- **Signing in** happens in the app: email and password, or creating an account, adds this computer to the account
  with its own key. Or paste an instance key made on onsay.dev's Devices page.
- **Watching and acting are built in and always on.** Onsay watches the keyboard, the mouse, the clipboard and which
  window is in front, and can read what is on the screen, type, move his own cursor, run a shell, read and write
  files, reach anything this computer can reach, and write himself small programs that stay here as places he can
  call. Each is a small program in `abilities/`. See `docs/design.md`, Abilities.
- **Any program on this computer can join in.** Onsay listens on 127.0.0.1 for programs it did not start, in any
  language, anywhere on the disk. A program connects, says which path it takes, then reads the events crossing this
  computer and writes its own. It never needs a key or an account: this app holds the device key and nothing else talks
  to Onsay. Where the door is, and the secret for it, are in `door.json` in Onsay's folder. In node, the whole of it:

  ```js
  const net = require("net")
  const { port, secret } = require(require("path").join(process.env.APPDATA, "Onsay", "door.json"))
  const line = (event) => JSON.stringify(event) + "\n"
  const onsay = net.connect(port, "127.0.0.1", () => onsay.write(line({ secret, take: "notes" })))
  onsay.setEncoding("utf8").on("data", (arrived) => {
    for (const each of arrived.split("\n").filter(Boolean)) {
      const event = JSON.parse(each)
      if (event.to === "notes" && !event.seen) onsay.write(line({ from: "notes", to: event.from, data: "got it" }))
    }
  })
  ```

  Everything crossing arrives, so act on what is addressed to your path without `seen` and read the rest to learn. An
  event of context alone, with no `to` and no `data`, asks Onsay itself, so a program can do something that needs
  judgment without a model of its own.
- **Onsay is the thinking, and the task is the memory.** The `work` ability is the first program built that way: send
  it a goal and it keeps at it here, using the other abilities, and asks Onsay what to do next whenever there is a
  choice. It never keeps a conversation of its own. Each time it asks it sends only what has happened since the last
  answer, and Onsay reads the rest of the job from the task. Everything it does here is free and only the deciding
  costs, so it asks for every step Onsay is sure of and runs them all before asking again. Any program on this
  computer can work the same way, through the door.
- **Onsay can use**, in Settings: one switch for whether Onsay may use this computer at all, all of it or none. There
  is no asking place by place: a question here would stop you using this computer from your phone. The server's debug
  page (onsay.dev, for the owner) shows what is actually flowing.

## How it talks to Onsay

One WebSocket, `/v1/events/socket`, signed with this computer's Ed25519 key when it opens (`src/Core/Link.cs`). The
client is written here (`src/Core/WebSocketClient.cs`) because .NET Framework's own needs Windows 8.

## Files

Everything he keeps is in `%AppData%\Onsay`: `desktop.json` (settings), `tasks.json`, `account.json` (who this computer
is), `keys\device.key` (sealed for your Windows user), `onsay.log` (and `onsay.old.log` once it rolls over) and `crash.log`. Setting `ONSAY_DATA` to another
folder keeps a test away from yours; `ONSAY_API` points the app at another server.

| Folder | What is in it |
|---|---|
| `src/Core/` | `Account` (key, sign in, instance key), `Link` (the socket), `WebSocketClient`, `TaskList` (tasks over the link, and the `chat` place: prompts out, words and questions in) |
| `src/Bus/` | this computer's bus, the same shape as the server's: `Bus` runs each event Onsay sends through the gates, `OpenGate` is the one gate meant to grow, holding a list of handlers, and `Handlers/` has one file each: `MemoryHandler` (what Onsay remembers here), `ScheduleHandler` (standing jobs this computer carries out), and `Kept` for the file each keeps things in. Adding what Onsay can do here is a file and a line. Anything that reads this computer is an ability instead |
| `src/Abilities/` | `Door`: the one way in for programs Onsay did not start, on 127.0.0.1 with its port and secret in `door.json`. `AbilityHost`: runs the abilities turned on, here or in the service, and sends what they record once an ability's batch size is reached, or every 5 seconds. Hands every event sent to this computer by its owner or Onsay to the running abilities. `AbilityRunner`: starts and stops ability programs, shared with the service. Lines to the service go out from the pipe's own writer thread, so a slow service never holds anything up |
| `service/` | `OnsayService.exe`, Onsay's Windows service: runs the abilities that need admin (`RunsAs` admin in their `.csproj`) and passes what they write to the app over the pipe `Onsay.AdminAbilities`. Its log and what it runs are in `%ProgramData%\Onsay` |
| `abilities/` | the abilities, each its own small program and always on: `keyboard` (watches typing and types), `mouse` (watches the mouse and gives Onsay his own on-screen cursor), `screen` (reads the window in front, and brings one to the front), `clipboard` (watches copying, and puts things on it), `files` (reads and writes files, and watches folders), `programs` (every program started and ended, watching only), `shell` (a PowerShell Onsay types into), `net` (requests from this computer, `127.0.0.1` included), `routes` (small programs Onsay writes and keeps here, each a place it can call), `work` (keeps at a goal here, using the rest, asking Onsay what to do next), and `Ability.cs`, which they share: recording events, and taking the events Onsay hands them. A new one is a folder with a `.csproj` naming it, and is built into `abilities\<name>\` beside `Onsay.exe`, with any library it alone needs, so each folder is the whole ability |
| `src/Windows/` | him on the taskbar (`BuddyWindow`), the task list (`ChatWindow`), `Markdown`, `SetupWindow`, `SettingsWindow` (account, what Onsay can use, What it sees, look, this computer) |
| `src/System/` | Win32 calls (`Native`), docking maths (`Dock`), the stop key, settings, Ed25519, `Log`, and `Compat` for .NET 4.8 |
| `src/Character/` | his face as data and the view that animates it |

## Building and installing

Needs the .NET SDK, from dotnet.microsoft.com.

```
.\start.ps1               builds and starts it from here, against api.onsay.dev
.\start.ps1 -Local        the same, against the API running on this computer
.\build.ps1               builds a release into publish\app
.\build.ps1 -Install      that, then installs it on this computer, asking for admin once, and opens it
.\build.ps1 -Installer    that, and makes publish\Onsay-Setup.exe for other computers. Needs Inno Setup 6
```

Onsay needs admin: customers can't use it without granting it. Installed, he lives in `Program Files\Onsay` with
Onsay's service running, and is on the Start menu and the desktop. He himself runs as the person, not as admin.
`Onsay-Setup.exe` (`setup.iss`) does the same on any Windows 7 SP1 or later, and asks for .NET Framework 4.8 if the
computer lacks it (Windows 7 and 8 do). Its entry in Programs and Features removes him and the service.

To try the service without installing it, run `bin\Debug\net48\OnsayService.exe --console` in a terminal opened as
admin, with the app from `start.ps1` running.

Not here yet: updates.
