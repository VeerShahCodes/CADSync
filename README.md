# CADSync

**Keeps your CAD folder and the team's Google Drive folder in sync, like FreeFileSync.**
CADSync signs in to Google Drive directly (like FreeFileSync's "Access Online Storage"),
so **Google Drive for Desktop is not needed.** My Drive and shared drives both work.

Built by FRC Team 589.

## Download

**[Download CADSync.exe](https://github.com/VeerShahCodes/CADSync/releases/latest/download/CADSync.exe)**
(latest release), or use the team download page with the setup guide:
**https://cadsync-website.vercel.app**

![CADSync main window](docs/screenshot.png)

**New to CADSync?** Click **❓ Help** (or press **F1**) in the app for the full
instruction manual: setup, everyday use, conflicts, history, Inventor tips,
adding teammates and troubleshooting.

Press **Compare** to see what's different. Press **Sync** to send your changes to
Google Drive and get everyone else's. It works with every file type: Inventor
parts, assemblies and drawings, STEP files, PDFs, spreadsheets, and anything else.

What it adds over plain FreeFileSync:

* **It knows which side changed.** It remembers both folders from your last sync,
  so it can tell "I edited this" from "a teammate edited this" and sends or gets
  the file accordingly.
* **It never silently overwrites someone's work.** If a file was changed on
  *both* sides, it's marked **⚠ Choose…** and you decide which copy to keep.
* **Nothing is lost.** On Google Drive, a replaced file keeps its old content as a
  Drive *version*, and deleted files go to Drive's **Bin**. On your PC, every file
  it replaces or deletes is moved into a hidden `.cadsync\versions` folder first
  (kept for 30 days by default).
* **History.** The History tab shows who sent what, when, and their note, and
  can bring back the previous version of any file.

---

## One-time: create CADSync's Google sign-in ID

Google only lets an app sign people in if the app has its own **OAuth client ID**
(FreeFileSync has one built in). **One person on the team does this once**, takes
about 5 minutes and is free. Everyone else just uses the file it produces.

1. Go to <https://console.cloud.google.com/> and sign in (the team's Google account is best).
2. Top bar → project picker → **New project**. Name it `CADSync` → **Create**, then select it.
3. **APIs & Services → Library**, search **Google Drive API** → **Enable**.
4. **APIs & Services → OAuth consent screen** (also called *Google Auth Platform*) → **Get started**:
   * App name `CADSync`, your email as support and contact email.
   * **Audience:** choose **Internal** if your team's accounts are all in one
     Google Workspace (e.g. a school domain) — simplest, no limits.
     Otherwise choose **External**.
5. **Clients** (or **Credentials → Create credentials → OAuth client ID**):
   * Application type: **Desktop app**, name `CADSync` → **Create**.
   * **Download JSON** and rename the file to **`google-client.json`**.
6. If you chose **External**, go to **Audience** and either:
   * **Publish app** (recommended). Google first wants a homepage and privacy
     policy link under **Branding** (you can point both at the CADSync website,
     `https://cadsync-website.vercel.app` and `.../privacy`). Teammates see a
     "Google hasn't verified this app" screen the first time: click
     **Advanced → Go to CADSync (unsafe)**. That's normal for a team-made app.
     Sign-ins then last indefinitely. Unverified apps are capped at 100 users.
   * or stay in **Testing** and add each teammate's email under **Test users**.
     In Testing mode Google ends sign-ins after **7 days**, so people have to
     sign in again weekly (CADSync opens the browser for that automatically).

Share `google-client.json` with the team, e.g. put it **next to `CADSync.exe`** in
the team Drive. CADSync also accepts it through **Import google-client.json…** in the
Google Drive window, or you can build it into the exe (see *For developers*).

> `google-client.json` lets an app *ask* people to sign in; it doesn't give access
> to anyone's files by itself. Still, keep it within the team and out of public git
> repositories (it's in `.gitignore`).

## Setup (each teammate, once)

Copy **`CADSync.exe`** (and `google-client.json`, unless it's built in) anywhere,
e.g. your Desktop, and double-click it. There is nothing to install.

> Windows may show "Windows protected your PC" the first time, because the app
> isn't from the Microsoft Store. Click **More info → Run anyway**.

1. Type your **name**. It's shown in History.
2. **This PC:** click **Browse…** and choose your Inventor project folder (or an
   empty folder to download everything into).
3. **Google Drive:** click **☁ Google Drive…**. This opens the connect window:

   ![Connect to Google Drive](docs/connect.png)

   1. **Add account…** opens your browser. Sign in with the Google account that has
      the team CAD files, and allow CADSync to see and edit your Drive files.
      (You can add several accounts.)
   2. **Drive:** pick **My Drive** or the team **shared drive**
      (e.g. `FRC Team Shared Drive`, `2027_..._CAD`).
   3. **Folder:** click **Browse…** and pick the team CAD folder on that drive
      (or make one with **New folder…**). Then **Connect**.
4. CADSync compares the two automatically.

Your sign-in is remembered on this PC only (`%APPDATA%\CADSync\google\`).
**Disconnect** in the Google Drive window signs CADSync out again.

> Already use Google Drive for Desktop, a USB stick or a network share? Click
> **Folder…** instead of *Google Drive…* to sync with any folder.

---

## Daily use

```
   Compare  →  check the list  →  Sync
```

1. **Compare** reads both folders and lists every file that's different.
2. Check the **Action** column:

   | Action | Meaning |
   |---|---|
   | → **Send to Drive** | You changed or added it. Your copy goes to the team. |
   | ← **Get from Drive** | A teammate changed or added it. You get their copy. |
   | ✕ **Delete on Drive** | You deleted it, so it's deleted for the team too. |
   | ✕ **Delete on this PC** | A teammate deleted it, so it's deleted for you too. |
   | ⚠ **Choose…** | **Changed on BOTH sides.** Click it and pick which copy to keep. |
   | – **Skip** | Leave this file alone this time. |

   **Click any Action to change it.** You can also select several rows and
   right-click them.
3. **Sync** does it. If you're sending files, it asks *"What did you change?"*.
   Write a short note so teammates know (you can leave it blank).

While Compare and Sync run, a box above the list shows a **timer**, **how many
files are done and how many are left**, the amount copied, the speed and
**about how long is left**. Each file in the list turns **⏳** while it's copied
and **✓ Done** when it's finished. **■ Stop** stops after the current file.

![Syncing](docs/syncing.png)

**Sync before you start working, and again when you're done.** The longer
you wait, the more likely two people edit the same file.

### Tips for Inventor

* **Close files in Inventor before you sync**, especially ones you're about to
  get from Drive. Windows won't let CADSync replace a file that's open. CADSync
  tells you which files it couldn't update, and you just sync again.
* **Send an assembly together with its new parts.** An assembly points to its
  parts by file name, so if the parts don't reach Drive, everyone else gets
  "missing file" errors.
* **Tell people what you're working on** (e.g. in your team chat). Inventor
  files can't be merged, so when two people edit the same part, one person's
  changes have to be thrown away (they can still be recovered from History).

### "⚠ Choose…" (conflicts)

This means the file was changed **both** on your PC and on Drive since your
last sync. Talk to the teammate, then click the action and choose:

* **→ Send to Drive** to keep your copy. Theirs stays in the file's Drive version history.
* **← Get from Drive** to keep their copy. Yours is kept in your `.cadsync\versions`.
* **Keep the newer copy** to keep whichever was saved most recently.

The first time you sync a folder you already had (for example from the old
FreeFileSync setup), files that are identical on both sides are recognized
automatically. Only files that really differ ask you to choose.

### History and getting old versions back

The **History** tab lists every sync that changed the team copy: when, who,
their note, and the files. Select an entry and a file, then:

* **↺ Restore the version before this sync** puts the older copy back into your
  folder. Press **Sync** to send it to the team.
* **Save old version as…** downloads the older copy somewhere else, so you can open
  it next to the current one.

Old copies come from Google Drive's own version history and Bin (Drive keeps
replaced versions for 30 days and Bin items for 30 days), so you can also find them
on drive.google.com: right-click a file → **File information → Manage versions**.
Your own replaced files are in `.cadsync\versions\<date time>\` in your folder (the
folder is hidden: *View → Show → Hidden items* in Explorer).

The history notes themselves are small files in a `.cadsync\history` folder inside
the team folder on Drive. Leave that folder alone.

---

## Team: leaders, admins and members

![The Team tab](docs/team.png)

The **Team** tab (needs Google Drive sign-in) shows everyone who syncs the Drive folder:
role, Google Drive access, last sync and activity this week. The roster is stored on the
Drive as `.cadsync/team.json`, so everyone sees the same team.

- **Leader**: sets up the team, makes people admins or leaders, sets the team rules.
- **Admin**: adds and removes members, restores old versions, deletes files on Drive.
- **Member**: compares and syncs.
- **Not on the team**: can Compare, can't Sync.

Team rules (leader only): whether members can delete files on Drive (if not, their deletes
are skipped, and on a shared drive they can be made Contributors so Google blocks deletes too),
and whether members can restore old versions (off by default).

**Add person…** can also share the shared drive with the new person, with the Drive role
that matches their team role. CADSync's roles are enforced in the app; Google Drive's sharing
roles are the hard lock.

## Settings

Click **⚙ Settings** to change:

* **Your name**
* **Files never to sync.** By default these are Inventor's `OldVersions\` backup
  folders, `~` temp files, `.lck` lock files, `desktop.ini`, `Thumbs.db`, and
  FreeFileSync's own files (`sync.ffs_db`, `sync.ffs_lock`, …).
  Add one rule per line: `Renders\` (a folder), `*.bak` (a file type), or
  `~*` (names starting with ~).
* **How many days to keep replaced and deleted files** on your PC (and in the team
  folder when you use *Folder…*). The default is 30, and 0 keeps them forever.
* **Whether to ask "What did you change?"**

Settings are stored in `%APPDATA%\CADSync\settings.json`.

---

## How it decides (for the curious)

Two copies of a file are "the same" when they have the **same size and the same
modified time** (within 2 seconds). Size alone isn't enough, since an edit can
leave the size unchanged. CADSync sets each file's modified time on Drive to the
time it was saved on your PC, so the times line up. The first time a folder is
synced, files with the same size are also compared by content (Drive's MD5
checksum), so identical files are never re-sent.

After every sync, CADSync records the size and time of each file on both sides
in `.cadsync\last-sync.json` (in your folder). At the next Compare, it checks
each side against that record:

| Your copy | Drive copy | Result |
|---|---|---|
| changed | unchanged | **Send** |
| unchanged | changed | **Get** |
| changed | changed | **⚠ Choose** |
| deleted | unchanged | **Delete on Drive** |
| unchanged | deleted | **Delete on this PC** |
| new | (none) | **Send** |
| (none) | new | **Get** |

Just before it touches a file, CADSync checks the file again (on Drive too). If someone changed
it after you pressed Compare, that file is skipped, and you're asked to compare
again. Copies go to a temporary file first and are then swapped in, so a
half-copied file never appears in either folder.

---

## For developers

The app is C# / .NET 10, using Windows Forms and the Google Drive API v3.

```
src/CADSync.Core/                sync engine: compare, decide, copy, history (no UI)
  IRemoteStore.cs                "the team copy": FolderRemote.cs or GoogleDrive/GoogleDriveRemote.cs
  GoogleDrive/                   Drive API store, account sign-in, client ID loading
src/CADSync.App/                 the Windows app (MainForm.cs, GoogleDriveDialog.cs, Dialogs.cs)
tests/CADSync.Tests/             xUnit tests; each sync test runs against a real folder
                                 AND an in-memory fake Google Drive (FakeDrive.cs)
```

```powershell
dotnet test
dotnet run --project src\CADSync.App
dotnet publish src\CADSync.App -c Release -o dist     # -> dist\CADSync.exe (single file, ~50 MB)
```

To **build the sign-in ID into the exe** (so teammates only need `CADSync.exe`), put
`google-client.json` in `src\CADSync.App\` before `dotnet publish`. CADSync looks for
the client file next to the exe first, then `%APPDATA%\CADSync\google-client.json`
(from *Import*), then the built-in copy.

The published `CADSync.exe` includes .NET, so teammates don't need to install
anything. The easiest way to share it is to put it in the team Google Drive.

The earlier Python prototype (lock-based check-in/check-out) is in `old-python/`
for reference.
