using System; using System.Collections.Generic; using System.Diagnostics; using System.Drawing;
using System.IO; using System.Reflection; using System.Windows.Forms; using Microsoft.Win32;
class SetupCheck : Form {
  static string Dir = AppDomain.CurrentDomain.BaseDirectory;
  TableLayoutPanel grid = new TableLayoutPanel();
  static bool Found(string check) {
    string kind = check.Substring(0, check.IndexOf(':')), val = check.Substring(kind.Length + 1);
    foreach (string raw in val.Split(';')) {
      string v = Environment.ExpandEnvironmentVariables(raw);
      if (kind == "file" && File.Exists(Path.Combine(Dir, v))) return true;
      if (kind == "file" && !v.Contains("\\")) foreach (string d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        try { if (File.Exists(Path.Combine(d, v))) return true; } catch { }
      if (kind == "reg") foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        foreach (RegistryHive hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
          using (RegistryKey b = RegistryKey.OpenBaseKey(hive, view)) using (RegistryKey k = b.OpenSubKey(v)) if (k != null) return true;
    }
    return false;
  }
  static void Install(string how) {
    string kind = how.Substring(0, how.IndexOf(':')), val = how.Substring(kind.Length + 1);
    try {
      if (kind == "winget") Process.Start("cmd.exe", "/k winget install -e --id " + val);
      else if (kind == "ps1") Process.Start("powershell.exe", "-NoExit -NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(Dir, val) + "\"");
      else Process.Start(val);
    } catch (Exception ex) { MessageBox.Show(ex.Message); }
  }
  void Fill() {
    grid.Controls.Clear();
    string list;
    using (var r = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("needs"))) list = r.ReadToEnd();
    foreach (string line in list.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
      string[] f = line.Split('|');
      bool ok = Found(f[1]);
      grid.Controls.Add(new Label { Text = f[0], AutoSize = true, Margin = new Padding(8) });
      grid.Controls.Add(new Label { Text = ok ? "Installed" : "Missing", ForeColor = ok ? Color.Green : Color.Red, AutoSize = true, Margin = new Padding(8) });
      var btn = new Button { Text = f[2].StartsWith("url:") ? "Get it" : "Install", Enabled = !ok, AutoSize = true };
      string how = f[2]; btn.Click += delegate { Install(how); };
      grid.Controls.Add(btn);
    }
    var again = new Button { Text = "Check again", AutoSize = true };
    again.Click += delegate { BeginInvoke((Action)Fill); };
    grid.Controls.Add(again);
  }
  SetupCheck() {
    Text = "Setup Check"; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; StartPosition = FormStartPosition.CenterScreen;
    grid.ColumnCount = 3; grid.AutoSize = true; grid.Padding = new Padding(10); Controls.Add(grid); Fill();
  }
  [STAThread] static void Main() { Application.EnableVisualStyles(); Application.Run(new SetupCheck()); }
}
