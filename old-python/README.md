# CADSync

**Version control for our Inventor CAD, like GitHub but with check-out/check-in.**

CADSync replaces the old FreeFileSync workflow. The team's shared Google Drive
folder is still the "source of truth". CADSync adds the parts that were missing:

* **Who changed what, and why.** Every upload is a *commit* with your name, the
  time, and a message.
* **History.** Every old version is kept, and you can restore any of them.
* **No more overwriting each other.** You *lock* (check out) a file before
  editing it, so nobody else can commit it until you're done.

Inventor files can't be merged the way code can. If two people edit the same
part, one person's work is lost. **Locks are how we prevent that, so please
use them.**

---

## One-time setup (every teammate)

### 1. Install Google Drive for Desktop

Install it from <https://www.google.com/drive/download/>, sign in with the
account that can see the team CAD folder, and make sure the folder appears in
Explorer, for example `G:\Shared drives\Robotics\TeamCAD` or
`G:\My Drive\TeamCAD`.

> **Tip:** In Drive's settings, choose **"Mirror files"** (or mark the CAD folder
> "Available offline"). This keeps every file on your disk, which makes CADSync
> faster and lets it work without internet.

### 2. Install Python and CADSync

1. Install **Python 3.11 or newer** from <https://www.python.org/downloads/>.
   In the installer, tick **"Add python.exe to PATH"**.
2. Open **PowerShell** in the CADSync folder (the folder this README is in) and run:

   ```powershell
   py -m pip install ".[gui]"
   ```

   This installs two commands: `cadsync-gui` (the app) and `cadsync` (the command line).

### 3. Start the app and connect the project

```powershell
cadsync-gui
```

1. Enter your **name**. Teammates see it on your commits and locks.
2. **Add project**:
   * **Project name**: anything, e.g. `Robot 2027`
   * **Your local folder**: where you keep your Inventor project. It can be
     your existing FreeFileSync copy, or a new empty folder.
   * **Shared Drive folder**: the team folder inside Google Drive, e.g.
     `G:\Shared drives\Robotics\TeamCAD`
3. Click **⬇ Pull** to download everything you don't have yet.

If your local folder already had files, any that are identical to the Drive
copy show as up to date right away. Files that differ show as **Conflict**, so
you can decide which copy to keep (see below).

> **Stop using FreeFileSync for this folder.** Running both will cause trouble.

### Only the first person: create the shared folder

**One person** (the CAD lead) does this once. When you add the project and point
it at the existing team Drive folder, CADSync asks
**"Set it up as a CADSync shared folder?"**. Click **Yes**. All files already in
the folder are recorded as the first commit ("Initial import"). After that,
everyone else just adds the project as described above.

Command-line equivalent: `cadsync init-remote "G:\Shared drives\Robotics\TeamCAD" --name "Robot 2027"`

---

## Daily workflow

```
   Pull  →  Lock  →  edit in Inventor  →  Save  →  Commit (with a message)
```

1. **⬇ Pull** first, so you're working on the latest version.
2. **Select the files you'll edit and click 🔒 Lock.** Add a note if it helps
   ("redoing intake plates"). Everyone else now sees *Locked by you*.
   * If a file says **Locked by Sam**, don't edit it. Ask Sam first.
3. Edit and save in Inventor as usual.
4. Back in CADSync, click **⟳ Refresh**. Your edited files show as
   **Modified locally** (or **New**/**Deleted**).
5. Tick the files and click **⬆ Commit…**, then write a message that says
   *what* changed and *why*: "Widen intake bracket 2mm so the roller clears".
   Committing uploads the files, saves the old versions in history, and
   releases your locks.

### Assemblies: commit the parts too!

An assembly (`.iam`) points to its parts by file path. If you commit an assembly
but not the **new** parts you added to it, everyone else opens it to
"missing file" errors. **Commit the assembly and its new/changed parts
together.** CADSync warns you when you commit an assembly while new parts in
the same folder are left unticked.

### What the statuses mean

| Status | Meaning | What to do |
|---|---|---|
| Up to date | Same as the shared copy | Nothing |
| **Modified locally** | You changed it and haven't committed it | Commit when you're done |
| **New** | Only exists on your computer | Commit it (with the assembly that uses it) |
| **Deleted locally** | You deleted it | Commit to delete it for everyone |
| **Out of date** | A teammate committed a newer version | **Pull** |
| **Conflict** | You AND a teammate both changed it | See below |
| ⚠ not locked | You edited it without locking it | Lock it now, then check nobody else is editing it |
| Locked by *name* | Someone is working on it | Don't edit it |

### Conflicts

A conflict means two people edited the same file (usually because someone
skipped locking). When you **Pull**, CADSync asks what to do with each one:

* **Take theirs**: your copy is backed up to `.cadsync\backups\<date-time>\`
  inside your project folder, and you get the teammate's version.
* **Keep mine**: your version stays, and committing it replaces theirs. Their
  version stays in history, so nothing is permanently lost.
* **Decide later**: nothing changes.

Talk to the other person before choosing.

### History and restoring old versions

The **History** tab lists every commit: who made it, when, the message, and the
files. Select a file in a commit, then:

* **Restore this version** copies that version into your local folder. It then
  shows as *Modified*, and you commit it to make it the latest for everyone.
* **Save a copy as…** saves that version somewhere else, so you can open it
  next to the current one.
* **File history…** shows every version of that one file.

You can also right-click any file in the Files tab and choose **History…**.

### Someone forgot to unlock a file

If they've gone home and you really need the file, right-click it and choose
**Force unlock**. Tell them, because any unsaved work of theirs will conflict.

---

## Good to know

* **What isn't tracked:** Inventor's `OldVersions` folders, `~` temp files and
  `.lck` lock files, plus `desktop.ini`/`Thumbs.db`. To ignore more for the
  whole team, create a text file called `.cadsyncignore` in the root of the
  shared Drive folder, with one pattern per line (`*.stp`, `Renders/`, ...).
* **Google Drive takes a moment to sync.** A teammate's commit may take up to a
  minute to show up for you. If a pull says *"Google Drive is probably still
  syncing"*, wait a bit and pull again. CADSync checks every file's fingerprint
  (SHA-256), so you never get half-copied files.
* **Close the file in Inventor** before pulling a newer version of it. Windows
  won't let CADSync replace a file that's open.
* **Don't edit files directly in the Drive folder.** Always work in your local
  folder and commit.
* Where things are stored:
  * `<Drive folder>\.cadsync\` (hidden): commits, locks, and archived old versions
  * `<your folder>\.cadsync\` (hidden): what you last pulled, plus backups
  * `%APPDATA%\CADSync\config.json`: your name and project list

---

## Command line

Everything in the app also works from PowerShell, which is handy for scripting.
Run it inside your project folder, or add `-p "Robot 2027"`.

```powershell
cadsync set-name "Alex Chen"
cadsync add-project "Robot 2027" --local C:\CAD\Robot2027 --remote "G:\Shared drives\Robotics\TeamCAD"
cadsync status                      # what changed / out of date / locked
cadsync pull                        # get teammates' changes
cadsync pull --theirs Intake\Plate.ipt   # resolve a conflict by taking their version
cadsync lock Intake\Plate.ipt --note "adding lightening holes"
cadsync commit -m "Lighten intake plate" Intake\Plate.ipt
cadsync commit --all -m "Finish intake v2"
cadsync locks                       # who has what checked out
cadsync log                         # history
cadsync log --file Intake\Plate.ipt
cadsync restore Intake\Plate.ipt 3fa9c1
cadsync unlock Intake\Plate.ipt
```

`cadsync --help` and `cadsync <command> --help` list every option.

---

## For developers

```powershell
py -m pip install -e ".[gui,dev]"
py -m pytest
```

* `cadsync/repo.py` is the core (status, pull, lock, commit, history). It has no
  GUI code, so the CLI, the GUI and the tests all use it.
* `cadsync/backend/` is the remote. `FolderBackend` uses a synced folder. A
  Google Drive API backend would implement the same `RemoteBackend` interface.
* `cadsync/checks.py` holds the pre-commit checks. A real assembly dependency
  checker goes there.
* The tests use a temporary folder as a fake Drive, with two simulated
  teammates, Alice and Bob.
* [docs/DESIGN.md](docs/DESIGN.md) has the file formats and the reasoning behind
  them (for example, why there is one file per commit instead of a single
  `commits.json`).
