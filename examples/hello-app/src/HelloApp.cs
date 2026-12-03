// A tiny example app for GanlanSetup. Build: build.cmd (uses the C# compiler that ships with Windows).
using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

[assembly: AssemblyTitle("Hello App")]
[assembly: AssemblyProduct("Hello App")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

static class HelloApp
{
    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        string settings = Path.Combine(dir, "settings.json");
        int runs = 0;
        try { if (File.Exists(settings)) int.TryParse(File.ReadAllText(settings).Trim().Trim('{', '}').Split(':')[1], out runs); } catch (Exception) { }
        try { File.WriteAllText(settings, "{\"runs\":" + (runs + 1) + "}"); } catch (Exception) { }

        var form = new Form { Text = "Hello App", Width = 360, Height = 180, StartPosition = FormStartPosition.CenterScreen, Font = new Font("Segoe UI", 10f) };
        form.Controls.Add(new Label { Text = "Hello! This app was installed with GanlanSetup.\nStarted " + (runs + 1) + " time(s).", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter });
        Application.Run(form);
    }
}
