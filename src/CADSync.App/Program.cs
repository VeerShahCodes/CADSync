using CADSync.Core;

namespace CADSync.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) =>
            MessageBox.Show(e.Exception.Message, "CADSync: unexpected error", MessageBoxButtons.OK, MessageBoxIcon.Error);

        // A google-client.json placed in src\CADSync.App at build time is built into the exe,
        // so teammates don't need the file.
        using (var s = typeof(Program).Assembly.GetManifestResourceStream(GoogleClient.FileName))
        {
            if (s is not null)
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                GoogleClient.Embedded = ms.ToArray();
            }
        }
        Application.Run(new MainForm());
    }
}
