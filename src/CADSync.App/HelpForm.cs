namespace CADSync.App;

/// <summary>
/// The built-in instruction manual (❓ Help or F1): topics on the left, the page on the right.
/// Pages are written in a tiny markup:
///   # Heading      ## Sub-heading      - bullet      1. step      **bold**      > tip
/// </summary>
internal sealed class HelpForm : Form
{
    private readonly ListBox _topics = new() { Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.None };
    private readonly RichTextBox _page = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Color.White,
        DetectUrls = true, ScrollBars = RichTextBoxScrollBars.Vertical,
    };

    public HelpForm()
    {
        Text = "CADSync manual";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        ShowIcon = false;
        ClientSize = new Size(LogicalToDeviceUnits(1000), LogicalToDeviceUnits(700));
        MinimumSize = new Size(LogicalToDeviceUnits(700), LogicalToDeviceUnits(450));

        foreach (var t in Manual.Topics) _topics.Items.Add(t.Title);
        _topics.Font = new Font("Segoe UI", 10.5f);
        _topics.ItemHeight = _topics.Font.Height + LogicalToDeviceUnits(10);
        _topics.DrawMode = DrawMode.OwnerDrawFixed;
        _topics.DrawItem += DrawTopic;
        _topics.SelectedIndexChanged += (_, _) => ShowTopic(_topics.SelectedIndex);
        _page.LinkClicked += (_, e) => { if (e.LinkText is { } url) GoogleDriveDialog.OpenUrl(url); };

        var left = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8), BackColor = Color.FromArgb(245, 246, 248) };
        _topics.BackColor = left.BackColor;
        left.Controls.Add(_topics);
        var right = new Panel { Dock = DockStyle.Fill, Padding = new Padding(24, 16, 16, 8), BackColor = Color.White };
        right.Controls.Add(_page);

        var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1 };
        split.Panel1.Controls.Add(left);
        split.Panel2.Controls.Add(right);
        Controls.Add(split);
        Load += (_, _) =>
        {
            split.SplitterDistance = LogicalToDeviceUnits(260);
            _topics.SelectedIndex = 0;
        };
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
    }

    private void DrawTopic(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        bool sel = (e.State & DrawItemState.Selected) != 0;
        using (var b = new SolidBrush(sel ? Color.FromArgb(26, 115, 232) : _topics.BackColor)) e.Graphics.FillRectangle(b, e.Bounds);
        var r = e.Bounds;
        r.X += LogicalToDeviceUnits(10);
        r.Width -= LogicalToDeviceUnits(10);
        TextRenderer.DrawText(e.Graphics, (string)_topics.Items[e.Index], _topics.Font, r,
            sel ? Color.White : Color.Black, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    private void ShowTopic(int index)
    {
        if (index < 0) return;
        Render(_page, Manual.Topics[index].Body);
        _page.SelectionStart = 0;
        _page.ScrollToCaret();
    }

    // ------------------------------------------------------------------ tiny markup renderer

    private static readonly Font H1 = new("Segoe UI Semibold", 17f);
    private static readonly Font H2 = new("Segoe UI Semibold", 12.5f);
    private static readonly Font Body = new("Segoe UI", 10.5f);
    private static readonly Font Bold = new("Segoe UI Semibold", 10.5f);
    private static readonly Color Accent = Color.FromArgb(26, 115, 232);

    internal static void Render(RichTextBox box, string text)
    {
        box.SuspendLayout();
        box.Clear();
        foreach (var raw in text.Trim('\n').Split('\n'))
        {
            var line = raw.TrimEnd();
            box.SelectionIndent = 0;
            box.SelectionHangingIndent = 0;
            box.SelectionBullet = false;
            box.SelectionBackColor = box.BackColor;
            if (line.StartsWith("# "))
            {
                Append(box, line[2..] + "\n", H1, Accent);
                Append(box, "\n", new Font("Segoe UI", 4f), Color.Black);
            }
            else if (line.StartsWith("## "))
            {
                Append(box, "\n", new Font("Segoe UI", 5f), Color.Black);
                Append(box, line[3..] + "\n", H2, Color.FromArgb(32, 33, 36));
            }
            else if (line.StartsWith("- "))
            {
                box.SelectionBullet = true;
                box.SelectionIndent = 14;
                box.SelectionHangingIndent = 6;
                Inline(box, line[2..]);
                box.AppendText("\n");
                box.SelectionBullet = false;
            }
            else if (line.Length > 2 && char.IsDigit(line[0]) && (line[1] == '.' || (char.IsDigit(line[1]) && line[2] == '.')))
            {
                int dot = line.IndexOf('.');
                box.SelectionIndent = 14;
                box.SelectionHangingIndent = 22;
                Append(box, line[..(dot + 1)] + "  ", Bold, Accent);
                Inline(box, line[(dot + 1)..].TrimStart());
                box.AppendText("\n");
            }
            else if (line.StartsWith("> "))
            {
                box.SelectionIndent = 8;
                Append(box, "Tip:  ", Bold, Accent);
                Inline(box, line[2..], Color.FromArgb(80, 80, 80));
                box.AppendText("\n");
            }
            else
            {
                Inline(box, line);
                box.AppendText("\n");
            }
        }
        box.ResumeLayout();
    }

    /// <summary>Text with **bold** parts.</summary>
    private static void Inline(RichTextBox box, string text, Color? color = null)
    {
        var parts = text.Split("**");
        for (int i = 0; i < parts.Length; i++)
            Append(box, parts[i], i % 2 == 1 ? Bold : Body, color ?? Color.FromArgb(32, 33, 36));
    }

    private static void Append(RichTextBox box, string text, Font font, Color color)
    {
        box.SelectionStart = box.TextLength;
        box.SelectionLength = 0;
        box.SelectionFont = font;
        box.SelectionColor = color;
        box.AppendText(text);
    }
}

/// <summary>The manual's text. Keep it short, plain and practical.</summary>
internal static class Manual
{
    internal sealed record Topic(string Title, string Body);

    public static readonly Topic[] Topics =
    [
        new("Welcome: what CADSync does", """
# Welcome to CADSync
CADSync keeps **your CAD folder on this PC** and **the team's folder on Google Drive** the same, like FreeFileSync, but made for a robotics team where several people edit the same robot.
It works with **every file type**: Inventor parts (.ipt), assemblies (.iam), drawings (.idw), presentations (.ipn), project files (.ipj), STEP files, PDFs, spreadsheets, pictures, anything.

## The idea in one line
**Compare → check the list → Sync.** Do it when you start working and again when you finish.

## What makes it safe
- **It knows who changed what.** It remembers both sides from your last sync, so it can tell "I edited this" from "a teammate edited this" and copies in the right direction.
- **It never quietly overwrites someone's work.** If a file was changed on both sides, it stops and asks you (⚠ Choose…).
- **Nothing is lost.** Replaced files keep their old version (on Google Drive in the file's version history, on your PC in a hidden .cadsync\versions folder). Deleted files on Drive go to Drive's Bin.
- **Everyone can see who did what.** The History tab lists every sync: who, when, which files, and their note.

## Where to start
- Setting up for the first time? Read **First-time setup**.
- Already set up? Read **Everyday use: Compare and Sync**.
- Something went wrong? Read **Troubleshooting**.
"""),

        new("First-time setup", """
# First-time setup
You do this once per PC. It takes about two minutes.

## What you need
- **CADSync.exe** and **google-client.json** in the same folder (your team lead shares these, e.g. in the team Google Drive). Copy both to your PC, for example to your Desktop or a folder in Documents.
- Any Google account can sign in. You need to be a **member of the team's shared drive** (or have the folder shared with you) to see the CAD.
- If your team uses the **Team** tab, a leader or admin also has to **add you to the team**, or you can look but not sync.

## Steps
1. Double-click **CADSync.exe**. If Windows says "Windows protected your PC", click **More info → Run anyway** (it's not from the Microsoft Store, that's all).
2. Type **your name**. Teammates see it in History.
3. Next to **This PC**, click **Browse…** and pick your Inventor project folder. If you don't have the CAD yet, make a new empty folder; everything gets downloaded into it.
4. Next to **Google Drive**, click **☁ Google Drive…**. In that window:
5. Click **➕ Add account…**. Your browser opens. Sign in with your Google account.
6. Google says **"Google hasn't verified this app"**. Click **Advanced**, then **Go to CADSync (unsafe)**. This is normal for an app the team made itself.
7. Allow CADSync to **see and edit your Google Drive files**, then go back to CADSync.
8. Under **Drive**, pick the team's **shared drive** (or My Drive if the folder is yours).
9. Under **Folder**, click **Browse…**, open the folders and pick the team CAD folder. Click **Choose this folder**, then **Connect**.
10. CADSync compares automatically. The first time, everything on Drive shows as **← Get from Drive**. Press **Sync** to download it all.

> If your folder already has a copy of the CAD (for example from FreeFileSync), that's fine. Files that are identical on both sides are recognized and left alone. Only files that really differ ask you to choose.

## Using a folder instead of Google Drive
Click **Folder…** instead of Google Drive… to sync with any folder: a network drive, a USB stick, or the G: drive from Google Drive for Desktop. Everything else works the same.
"""),

        new("Everyday use: Compare and Sync", """
# Everyday use
**Compare → check the list → Sync.**

## 1. Compare
Press **🔍 Compare** (or F5). CADSync reads your folder and the team folder and lists every file that's different. A blue box at the top shows what it's doing and a **timer**, so you can see it's still working.
When it's done, the line next to the buttons says how many files there are to sync, for example:
**12 files to sync:   → 3 send   ← 8 get   ✕ 1 delete   (24 MB)**

## 2. Check the list
Each file has an **Action** (what will happen) and a **Why** (what changed). Rows are coloured:
- **Green → Send to Drive**: you changed or added it. Your copy goes to the team.
- **Blue ← Get from Drive**: a teammate changed or added it. You get their copy.
- **Red ✕ Delete**: it was deleted on one side, so it's deleted on the other too.
- **Yellow ⚠ Choose…**: it was changed on **both** sides. You decide (see **Conflicts**).
**Click an Action to change it.** To change several files at once, select them (Ctrl-click or Shift-click) and right-click.
Type in **Search files** (Ctrl+F) to find a file or folder. Searching only changes what you see: Sync still does the whole list.
Tick **Show unchanged files** (top right of the list) to see every file, not just the different ones.

## 3. Sync
Press **⇄ Sync**. If you're sending files, CADSync asks **"What did you change?"**. Write a short note like "Lightened intake plate". Teammates see it in History.
While it syncs, the blue box shows:
- **how many files are done and how many are left** (and how many failed, if any)
- a progress bar
- **⏱ time elapsed and about how long is left**, plus the transfer speed
- which file it's working on right now
In the list, each file changes to **⏳** while it's being copied and **✓ Done** when it's finished.
Press **■ Stop** at any time. It stops after the current file; nothing is left half-copied. Press Sync again later to finish.
The taskbar icon shows the progress too, and flashes when it's done.
When it's done, CADSync compares again so you can see that everything is in sync (**✓ In sync**).

> Sync when you **start** working (to get everyone's changes) and when you **finish** (to share yours). The longer you wait, the more likely two people edit the same file.
"""),

        new("When a teammate is syncing", """
# When a teammate is syncing
**Only one person syncs a team folder at a time**, so nobody gets half of someone else's changes.

## What you see
- A **yellow strip** under the buttons: "Alex (ALEX-LAPTOP) is syncing: 40 of 120 files". You can look around and Compare, but Sync waits its turn.
- When they finish, the strip turns **blue**. **Click it** to compare again and get their changes, then Sync.
- If their laptop closes or loses its internet, the strip clears by itself after about two minutes.

## If your internet drops while you sync
CADSync **pauses** ("Waiting for internet…") and goes on by itself when the connection is back. Nothing is left half-copied. If a teammate started syncing meanwhile, yours waits for them to finish.
You can also press **■ Stop** and sync the rest later.

> Everyone needs CADSync **2.2 or newer** for this. Older versions don't show when they're syncing.
"""),

        new("What the actions mean", """
# What the actions mean
## Actions
- **→ Send to Drive**: copy your file to the team folder (replacing theirs; their old version is kept).
- **← Get from Drive**: copy the team's file to your PC (your old copy is kept in .cadsync\versions).
- **✕ Delete on Drive**: you deleted the file, so it's deleted for the team too (it goes to Drive's Bin).
- **✕ Delete on this PC**: a teammate deleted it, so it's deleted for you too (kept in .cadsync\versions).
- **⚠ Choose…**: changed on both sides. Nothing happens until you pick.
- **– Skip**: leave this file alone this time. It shows up again next Compare.

## The "Why" column
- **New on this PC / New on Drive**: the file only exists on one side.
- **Changed on this PC / Changed on Drive**: one side was edited since your last sync.
- **Deleted on this PC / Deleted on Drive**: one side deleted it since your last sync.
- **Changed on BOTH**: both sides were edited (a conflict).

## Right-click menu
- Pick an action for all selected files.
- **Keep the newer copy**: for conflicts, keep whichever was saved most recently.
- **Back to CADSync's choice**: undo your changes to the actions.
- **Show in Explorer**: open the file's folder. (For Google Drive it opens the folder in your browser.)
"""),

        new("Conflicts (⚠ Choose…)", """
# Conflicts: "⚠ Choose…"
A conflict means the same file was **changed on your PC and on Drive** since your last sync. Inventor files can't be merged, so one version has to win.

## What to do
1. **Talk to the teammate** who changed it (History shows who). Decide whose changes to keep.
2. Click the file's **⚠ Choose…** and pick:
- **→ Send to Drive** to keep **your** copy. Theirs stays in the file's Google Drive version history.
- **← Get from Drive** to keep **their** copy. Yours is moved to your .cadsync\versions folder.
- **Keep the newer copy** to keep whichever was saved last.
3. Press **Sync**.
If you don't choose, the file is simply **skipped**. CADSync never picks for you.

## Avoiding conflicts
- Sync before you start and after you finish.
- Tell the team (e.g. in your team chat) which parts or assemblies you're working on.
- Split big assemblies into sub-assemblies so people can work on different files.

> The losing version is never deleted. You can always get it back from **History** (see **History and old versions**).
"""),

        new("History and old versions", """
# History and getting old versions back
The **History (who sent what)** tab lists every sync that changed the team folder: **when, who, their note, and which files** (added, updated or deleted).

## Get an old version back
1. Click a sync in the top list, then a file in the bottom list.
2. Choose one:
- **↺ Restore the version before this sync** puts the older copy back into your folder (your current copy is kept in .cadsync\versions). Then press **Sync** to send it to the team. If your team has a leader, **only admins and leaders** can restore (the button says 🔒 Restore (admins only)). Ask an admin, or use Save old version as… to look at it.
- **Save old version as…** downloads the older copy somewhere else, so you can open it next to the current one.

## Where old versions live
- **On Google Drive**: each file's own version history (right-click a file on drive.google.com → File information → Manage versions). Deleted files are in Drive's **Bin**. Google keeps old versions and Bin items for **30 days**.
- **On your PC**: the hidden folder **.cadsync\versions\<date time>\** inside your CAD folder. To see it in Explorer: View → Show → Hidden items. Kept for 30 days by default (change it in Settings).

> Don't edit or delete the **.cadsync** folders (on your PC or on Drive). They hold CADSync's memory of the last sync and the History.
"""),

        new("Tips for Inventor", """
# Tips for Inventor
- **Close files in Inventor before you sync**, especially ones you're about to get from Drive. Windows won't let CADSync replace a file that's open. CADSync tells you which ones failed; close them and sync again.
- **Send an assembly together with its new parts.** An assembly only points to its parts by name. If you send the assembly but not the new parts, teammates get "missing file" errors.
- **Everyone should open the same project file (.ipj)** from inside the synced folder, so file paths match on every PC.
- **Don't rename or move files** while someone else is working on them. To CADSync a rename looks like "deleted one file, added another", and Inventor loses the link to it.
- Inventor's **OldVersions** folders, ~ temp files and .lck lock files are **never synced**. They're only useful on your own PC.
- Big files (big assemblies, STEP files) take a while on slow internet. The timer and "about … left" show how long.
"""),

        new("Settings and ignored files", """
# Settings
Click **⚙ Settings**.
- **Your name**: shown in History.
- **Never sync these**: one rule per line.
- **Folder\** (ends with \) ignores every folder with that name, e.g. Renders\
- ***.ext** ignores a file type, e.g. *.bak
- **~*** ignores names starting with ~
- **Archive\*.ipt** ignores .ipt files in an Archive folder
- **Reset to defaults** puts back the standard list (OldVersions\, ~*, *.lck, *.tmp, desktop.ini, Thumbs.db, FreeFileSync's *.ffs_* files…).
- **Keep replaced/deleted files for … days**: how long your PC keeps old copies in .cadsync\versions (0 = forever).
- **Ask "What did you change?"**: turn the message box on or off.
Settings are saved in %APPDATA%\CADSync\settings.json (just for you, on this PC).

## Switching the team folder or account
Click **☁ Google Drive…** again to pick another account, drive or folder. **Disconnect** signs CADSync out of a Google account on this PC (no files are touched).
"""),

        new("Team: leaders, admins, members", """
# Team: leaders, admins and members
The **Team** tab shows everyone who uses CADSync with this Drive folder: their **role**, their **Google Drive access**, when they **last synced**, and how much they synced this week. People who synced but aren't on the team show in grey.

## Setting up a team
1. Connect to the team's Drive folder with **☁ Google Drive…** (teams need Google sign-in, so CADSync knows who each person is).
2. Open the **Team** tab and click **Set up a team**. You become the **leader**.
3. Click **＋ Add person…** for each teammate: their name, their Google account, and a role.
The team list is saved on the Drive (in .cadsync\team.json), so everyone sees the same team.

## What each role can do
- **Member**: Compare and Sync. Can't restore old versions. Can't delete files on Drive if the leader turned that off.
- **Admin**: everything a member can do, plus **restore old versions**, **delete files on Drive**, and **add or remove members**.
- **Leader**: everything an admin can do, plus **make people admins or leaders** and change the **team rules**. A team always has at least one leader.
- **Not on the team**: can Compare to look, but **can't Sync**. Ask a leader or admin to add you.

## Team rules (leader only)
Click **⚙ Team rules…**:
- **Members can delete files on Google Drive**: if off, a member's deletes are skipped (the Why column says 🔒). On a shared drive, CADSync can also make members **Contributors**, so Google itself blocks their deletes.
- **Members can restore old versions from History**: off by default, so only admins restore.

> CADSync's roles are enforced in the app. The **Google Drive access** column is the real lock: someone with Content manager access could still change files on drive.google.com. Give people only the access they need.
"""),

        new("Adding a teammate", """
# Adding a teammate
Three things, once per person.

Any Google account can sign in to CADSync; nobody has to be added in Google Cloud. (Google allows up to 100 people to use an app it hasn't reviewed, which is plenty for a team.)

## 1. Add them to the team and give them Drive access
In the **Team** tab (admins and leaders), click **＋ Add person…**, type their name and Gmail, pick a role, and keep **"Also give them access to the team's Google Drive folder"** ticked. Google emails them an invite.
Sharing works if you're a **Manager** of the shared drive (or own the folder). If it can't, share it yourself on drive.google.com: add them as a member of the shared drive.

## 2. Send them the download page
**https://cadsync-website.vercel.app**: they download CADSync.exe and follow the setup steps there (or **First-time setup** here).

"""),

        new("Troubleshooting", """
# Troubleshooting
## "Access blocked: CADSync has not completed the Google verification process"
You're using an older copy of CADSync from before it was published, or the app was switched back to testing. Download the latest CADSync.exe from https://cadsync-website.vercel.app and try again.

## "Google hasn't verified this app"
Normal for an app a team made itself. Click **Advanced**, then **Go to CADSync (unsafe)**. CADSync only touches the Drive folder you pick.

## The browser opens to sign in again
Google sometimes asks again (for example after you change your password). Click your account and you're done.

## "The file is open in another program"
Close it in Inventor (or wherever it's open) and press Sync again. Other files still sync.

## "Changed after you pressed Compare. Compare again"
Someone changed the file while you were looking at the list. Press Compare, check, and Sync again. This protects their work.

## "You don't have permission" / 403
Your account can see the folder but can't change it. Ask for the **Content manager** or **Editor** role on the shared drive.

## "Can't reach Google Drive" / no internet
Check your internet connection and press Compare again. If it drops in the middle of a sync, the sync pauses and goes on by itself when you're back online.

## "There are two files called … on Google Drive"
Google Drive allows two files with the same name in one folder; Windows doesn't. Delete or rename one of them on drive.google.com.

## Google Docs, Sheets and Slides don't sync
Those aren't real files, so they can't be copied to a PC. Download them as .docx/.xlsx/.pdf if you need them in the CAD folder.

## It says to delete a lot of files
Stop and check you picked the right folders. CADSync warns you before deleting many files. Deleted files can still be recovered (Drive's Bin, .cadsync\versions).

## Compare is slow the first time
Reading a big shared drive takes a little while; the box shows how many folders and files it has found so far. Later compares are quicker.
"""),

        new("How CADSync decides", """
# How CADSync decides (the details)
## Same or different?
Two copies are **the same** when they have the **same size and the same modified time** (within 2 seconds). Size alone isn't enough, because an edit can keep the same size. When CADSync sends a file, it sets the file's time on Drive to the time it was saved on your PC, so the times match.
The **first time** a folder is synced, files with the same size but different times are also compared by **content** (an MD5 checksum), so identical files aren't copied again.

## Which way?
After every sync CADSync records the size and time of each file on both sides (in .cadsync\last-sync.json in your folder). Next time, it compares each side with that record:
- Changed here, not on Drive → **Send**
- Changed on Drive, not here → **Get**
- Changed on both → **⚠ Choose**
- Deleted here, unchanged on Drive → **Delete on Drive**
- Deleted on Drive, unchanged here → **Delete on this PC**
- Deleted on one side but **edited on the other** → **⚠ Choose** (never a silent delete)
- Only on one side and never synced → **copy it over**

## Safety checks during Sync
- Just before touching each file, CADSync checks it again. If someone changed it after you pressed Compare, that file is skipped and you're asked to compare again.
- Downloads go to a temporary file first and are swapped in at the end, so a half-copied file never appears.
- One failed file never stops the rest.
- If you switch to a different team folder, CADSync starts fresh instead of treating everything as deleted.
"""),
    ];
}
