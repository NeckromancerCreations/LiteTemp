// LiteTemp: tiny CPU and GPU temperature readout for Windows.
// CPU temps are read through the PawnIO driver using the AMDFamily17 / IntelMSR
// modules shipped with LibreHardwareMonitor (MPL 2.0). Register offsets ported
// from LibreHardwareMonitor's Amd17Cpu.cs and the Linux k10temp driver.
// GPU temps: NVIDIA via NVML (nvml.dll), AMD via ADL (atiadlxx.dll).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

[assembly: AssemblyTitle("LiteTemp")]
[assembly: AssemblyProduct("LiteTemp")]
[assembly: AssemblyDescription("Lightweight CPU, GPU and drive temperature monitor")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]

namespace LiteTemp
{
    // ------------------------------------------------------------------ PawnIO
    sealed class PawnIo : IDisposable
    {
        const uint DEVICE_TYPE = 41394u << 16;
        const uint IOCTL_LOAD = DEVICE_TYPE | (0x821u << 2);
        const uint IOCTL_EXEC = DEVICE_TYPE | (0x841u << 2);
        const int FN_NAME_LENGTH = 32;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, uint inSize, byte[] outBuf, uint outSize, out uint returned, IntPtr overlapped);

        SafeFileHandle _h;
        public bool Loaded { get { return _h != null && !_h.IsInvalid && !_h.IsClosed; } }
        public string Error;

        public static bool IsInstalled()
        {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (RegistryKey b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    using (RegistryKey k = b.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO"))
                        if (k != null) return true;
                }
                catch { }
            }
            return false;
        }

        public PawnIo(string resourceName)
        {
            _h = CreateFile(@"\\?\GLOBALROOT\Device\PawnIO", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
            if (_h.IsInvalid) { Error = "PawnIO open failed (" + Marshal.GetLastWin32Error() + ")"; _h = null; return; }

            byte[] bin;
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            using (MemoryStream m = new MemoryStream()) { s.CopyTo(m); bin = m.ToArray(); }

            uint ret;
            if (!DeviceIoControl(_h, IOCTL_LOAD, bin, (uint)bin.Length, null, 0, out ret, IntPtr.Zero))
            {
                Error = "PawnIO module load failed (" + Marshal.GetLastWin32Error() + ")";
                _h.Close(); _h = null;
            }
        }

        public bool Execute(string fn, long[] input, out long result)
        {
            result = 0;
            if (!Loaded) return false;
            byte[] inBuf = new byte[FN_NAME_LENGTH + input.Length * 8];
            byte[] nameBytes = Encoding.ASCII.GetBytes(fn);
            Buffer.BlockCopy(nameBytes, 0, inBuf, 0, Math.Min(FN_NAME_LENGTH - 1, nameBytes.Length));
            Buffer.BlockCopy(input, 0, inBuf, FN_NAME_LENGTH, input.Length * 8);
            byte[] outBuf = new byte[8];
            uint read;
            if (!DeviceIoControl(_h, IOCTL_EXEC, inBuf, (uint)inBuf.Length, outBuf, 8, out read, IntPtr.Zero) || read < 8)
                return false;
            result = BitConverter.ToInt64(outBuf, 0);
            return true;
        }

        public void Dispose() { if (Loaded) _h.Close(); }
    }

    // ------------------------------------------------------------------ Readings
    sealed class Reading
    {
        public string Label;
        public float Value = float.NaN;
        public string Detail;   // smaller secondary text
        public string Note;     // shown instead of value when unavailable
    }

    // ------------------------------------------------------------------ CPU
    sealed class CpuReader : IDisposable
    {
        public string Name = "CPU";
        int _family, _model;
        bool _amd, _intel;
        PawnIo _pio;
        Mutex _pciMutex;
        float _intelTjMax = 100;
        public string Problem;
        public bool DriverMissing;
        public bool DriverFailed { get { return _pio != null && !_pio.Loaded; } }

        const uint THM_TCON_CUR_TMP = 0x00059800;
        const uint M70H_CCD1 = 0x00059954;
        const uint M61H_CCD1 = 0x00059B08;
        const uint F1AH_M00H_CCD1 = 0x000599F0;
        const uint CCD_VALID = 0x800;
        const uint RANGE_SEL = 0x80000;
        const uint TJ_SEL = 0x30000;

        public CpuReader()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    Name = ((k.GetValue("ProcessorNameString") as string) ?? "CPU").Trim();
                    string id = (k.GetValue("Identifier") as string) ?? "";
                    string vendor = (k.GetValue("VendorIdentifier") as string) ?? "";
                    _amd = vendor.Contains("AMD");
                    _intel = vendor.Contains("Intel");
                    string[] p = id.Split(' ');
                    for (int i = 0; i < p.Length - 1; i++)
                    {
                        if (p[i] == "Family") int.TryParse(p[i + 1], out _family);
                        if (p[i] == "Model") int.TryParse(p[i + 1], out _model);
                    }
                }
            }
            catch { }

            try { _pciMutex = new Mutex(false, @"Global\Access_PCI"); } catch { _pciMutex = null; }

            if (!PawnIo.IsInstalled())
            {
                Problem = "PawnIO driver not installed";
                DriverMissing = true;
                return;
            }

            if (_amd && _family >= 0x17)
                _pio = new PawnIo("LiteTemp.AMDFamily17.bin");
            else if (_intel)
            {
                _pio = new PawnIo("LiteTemp.IntelMSR.bin");
                long v;
                if (_pio.Execute("ioctl_read_msr", new long[] { 0x1A2 }, out v))
                {
                    int tj = (int)((v >> 16) & 0xFF);
                    if (tj > 50) _intelTjMax = tj;
                }
            }
            else
            {
                Problem = "Unsupported CPU family";
                return;
            }

            if (!_pio.Loaded) Problem = _pio.Error ?? "PawnIO unavailable";
        }

        bool ReadSmn(uint addr, out uint value)
        {
            long r;
            bool ok = _pio.Execute("ioctl_read_smn", new long[] { addr }, out r);
            value = (uint)r;
            return ok;
        }

        public Reading Read()
        {
            Reading rd = new Reading { Label = "CPU" };
            if (Problem != null) { rd.Note = Problem; return rd; }

            if (_intel)
            {
                long v;
                if (_pio.Execute("ioctl_read_msr", new long[] { 0x1B1 }, out v) && (v & 0x80000000L) != 0)
                    rd.Value = _intelTjMax - ((v >> 16) & 0x7F);
                else rd.Note = "read failed";
                return rd;
            }

            bool locked = false;
            try
            {
                if (_pciMutex != null)
                {
                    try { locked = _pciMutex.WaitOne(10); } catch (AbandonedMutexException) { locked = true; }
                    if (!locked) { rd.Note = "busy"; return rd; }
                }

                uint raw;
                if (!ReadSmn(THM_TCON_CUR_TMP, out raw)) { rd.Note = "read failed"; return rd; }
                bool offsetFlag = (raw & RANGE_SEL) != 0 || (raw & TJ_SEL) == TJ_SEL;
                float t = ((raw >> 21) * 125) * 0.001f;
                if (offsetFlag) t -= 49f;
                if (Name.Contains("1600X") || Name.Contains("1700X") || Name.Contains("1800X")) t -= 20f;
                else if (Name.Contains("2700X")) t -= 10f;
                else if (Name.Contains("Threadripper 19") || Name.Contains("Threadripper 29")) t -= 27f;
                rd.Value = t;

                // Per CCD temps
                uint ccdBase = 0; int ccdCount = 0; bool turin = _family == 0x1A && _model <= 0x2F;
                if (turin) { ccdBase = F1AH_M00H_CCD1; ccdCount = 16; }
                else if (_model == 0x61 || _model == 0x44) { ccdBase = M61H_CCD1; ccdCount = 8; }
                else if (_model == 0x31 || _model == 0x71 || _model == 0x21) { ccdBase = M70H_CCD1; ccdCount = 8; }

                if (ccdCount > 0)
                {
                    StringBuilder sb = new StringBuilder();
                    for (int i = 0; i < ccdCount; i++)
                    {
                        uint c;
                        if (!ReadSmn(ccdBase + (uint)i * 4, out c)) continue;
                        bool present = turin ? (c & CCD_VALID) != 0 : (c & 0xFFF) > 0;
                        float ct = (((c & 0xFFF) * 125f) - 305000f) * 0.001f;
                        if (present && ct < 125 && ct > -10)
                        {
                            if (sb.Length > 0) sb.Append("   ");
                            sb.Append("CCD").Append(i + 1).Append(' ').Append(ct.ToString("0")).Append('°');
                        }
                    }
                    if (sb.Length > 0) rd.Detail = sb.ToString();
                }
            }
            finally
            {
                if (locked) try { _pciMutex.ReleaseMutex(); } catch { }
            }
            return rd;
        }

        public void Dispose() { if (_pio != null) _pio.Dispose(); if (_pciMutex != null) _pciMutex.Close(); }
    }

    // ------------------------------------------------------------------ NVIDIA (NVML)
    static class Nvml
    {
        const string Dll = "nvml.dll";
        [DllImport(Dll)] public static extern int nvmlInit_v2();
        [DllImport(Dll)] public static extern int nvmlShutdown();
        [DllImport(Dll)] public static extern int nvmlDeviceGetCount_v2(out uint count);
        [DllImport(Dll)] public static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport(Dll)] public static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);
        [DllImport(Dll)] public static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temp);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr LoadLibrary(string path);

        public static bool TryLoad()
        {
            // nvml.dll lives in System32 on current drivers, older ones in the NVSMI folder.
            if (LoadLibrary("nvml.dll") != IntPtr.Zero) return true;
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return LoadLibrary(Path.Combine(pf, @"NVIDIA Corporation\NVSMI\nvml.dll")) != IntPtr.Zero;
        }
    }

    // ------------------------------------------------------------------ AMD (ADL)
    static class Adl
    {
        const string Dll = "atiadlxx.dll";
        public const int ADL_MAX_PATH = 256;
        public delegate IntPtr AllocDelegate(int size);
        public static AllocDelegate Alloc = Marshal.AllocHGlobal;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public struct AdapterInfo
        {
            public int Size;
            public int AdapterIndex;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string UDID;
            public int BusNumber;
            public int DeviceNumber;
            public int FunctionNumber;
            public int VendorID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string AdapterName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string DisplayName;
            public int Present;
            public int Exist;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string DriverPath;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string DriverPathExt;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string PNPString;
            public int OSDisplayIndex;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SensorData { public int supported; public int value; }

        [StructLayout(LayoutKind.Sequential)]
        public struct PMLogDataOutput
        {
            public int size;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public SensorData[] sensors;
        }

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int ADL2_Main_Control_Create(AllocDelegate cb, int connected, ref IntPtr ctx);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int ADL2_Main_Control_Destroy(IntPtr ctx);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr ctx, ref int n);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr ctx, IntPtr info, int size);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int ADL2_New_QueryPMLogData_Get(IntPtr ctx, int adapter, ref PMLogDataOutput data);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int ADL2_OverdriveN_Temperature_Get(IntPtr ctx, int adapter, int type, ref int temp);

        public const int PMLOG_TEMPERATURE_EDGE = 8;
        public const int PMLOG_TEMPERATURE_HOTSPOT = 27;
        public const int PMLOG_TEMPERATURE_GFX = 28;
    }

    sealed class GpuReader : IDisposable
    {
        sealed class Gpu
        {
            public string Name;
            public bool Nvidia;
            public IntPtr NvHandle;
            public int AdlIndex;
        }

        readonly List<Gpu> _gpus = new List<Gpu>();
        bool _nvml;
        IntPtr _adl = IntPtr.Zero;

        public GpuReader()
        {
            try
            {
                if (Nvml.TryLoad() && Nvml.nvmlInit_v2() == 0)
                {
                    _nvml = true;
                    uint n;
                    if (Nvml.nvmlDeviceGetCount_v2(out n) == 0)
                        for (uint i = 0; i < n; i++)
                        {
                            IntPtr h;
                            if (Nvml.nvmlDeviceGetHandleByIndex_v2(i, out h) != 0) continue;
                            byte[] nb = new byte[96];
                            Nvml.nvmlDeviceGetName(h, nb, (uint)nb.Length);
                            _gpus.Add(new Gpu { Name = Clean(Encoding.ASCII.GetString(nb).TrimEnd('\0')), Nvidia = true, NvHandle = h });
                        }
                }
            }
            catch { }

            try
            {
                if (Adl.ADL2_Main_Control_Create(Adl.Alloc, 1, ref _adl) == 0 && _adl != IntPtr.Zero)
                {
                    int n = 0;
                    Adl.ADL2_Adapter_NumberOfAdapters_Get(_adl, ref n);
                    if (n > 0)
                    {
                        int sz = Marshal.SizeOf(typeof(Adl.AdapterInfo));
                        IntPtr buf = Marshal.AllocHGlobal(sz * n);
                        try
                        {
                            if (Adl.ADL2_Adapter_AdapterInfo_Get(_adl, buf, sz * n) == 0)
                            {
                                HashSet<int> seenBus = new HashSet<int>();
                                for (int i = 0; i < n; i++)
                                {
                                    Adl.AdapterInfo ai = (Adl.AdapterInfo)Marshal.PtrToStructure(new IntPtr(buf.ToInt64() + (long)i * sz), typeof(Adl.AdapterInfo));
                                    if (ai.VendorID != 0x1002 || !seenBus.Add(ai.BusNumber)) continue;
                                    _gpus.Add(new Gpu { Name = Clean(ai.AdapterName), AdlIndex = ai.AdapterIndex });
                                }
                            }
                        }
                        finally { Marshal.FreeHGlobal(buf); }
                    }
                }
            }
            catch { _adl = IntPtr.Zero; }
        }

        static string Clean(string n)
        {
            if (string.IsNullOrEmpty(n)) return "GPU";
            n = n.Replace("NVIDIA ", "").Replace("GeForce ", "").Replace("AMD ", "").Replace("(TM)", "").Replace("(R)", "").Trim();
            if (n.Length > 22) n = n.Substring(0, 22);
            return n;
        }

        public int Count { get { return _gpus.Count; } }

        public List<Reading> Read()
        {
            List<Reading> list = new List<Reading>();
            foreach (Gpu g in _gpus)
            {
                Reading r = new Reading { Label = g.Name };
                try
                {
                    if (g.Nvidia)
                    {
                        uint t;
                        if (Nvml.nvmlDeviceGetTemperature(g.NvHandle, 0, out t) == 0) r.Value = t;
                        else r.Note = "n/a";
                    }
                    else
                    {
                        Adl.PMLogDataOutput d = new Adl.PMLogDataOutput { sensors = new Adl.SensorData[256] };
                        d.size = Marshal.SizeOf(typeof(Adl.PMLogDataOutput));
                        if (Adl.ADL2_New_QueryPMLogData_Get(_adl, g.AdlIndex, ref d) == 0)
                        {
                            Adl.SensorData e = d.sensors[Adl.PMLOG_TEMPERATURE_EDGE];
                            Adl.SensorData gfx = d.sensors[Adl.PMLOG_TEMPERATURE_GFX];
                            Adl.SensorData hs = d.sensors[Adl.PMLOG_TEMPERATURE_HOTSPOT];
                            if (e.supported != 0 && e.value > 0) r.Value = e.value;
                            else if (gfx.supported != 0 && gfx.value > 0) r.Value = gfx.value;
                            if (hs.supported != 0 && hs.value > 0) r.Detail = "Hotspot " + hs.value + "°";
                        }
                        if (float.IsNaN(r.Value))
                        {
                            int temp = 0; // OverdriveN fallback (millidegrees), type 1 = core
                            if (Adl.ADL2_OverdriveN_Temperature_Get(_adl, g.AdlIndex, 1, ref temp) == 0 && temp > 0)
                                r.Value = temp >= 1000 ? temp / 1000f : temp;
                            else r.Note = "n/a";
                        }
                    }
                }
                catch { r.Note = "n/a"; }
                list.Add(r);
            }
            return list;
        }

        public void Dispose()
        {
            try { if (_nvml) Nvml.nvmlShutdown(); } catch { }
            try { if (_adl != IntPtr.Zero) Adl.ADL2_Main_Control_Destroy(_adl); } catch { }
        }
    }

    // ------------------------------------------------------------------ Settings
    static class Settings
    {
        const string KeyPath = @"Software\LiteTemp";
        public static int Get(string name, int def)
        {
            try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath)) { object v = k == null ? null : k.GetValue(name); return v is int ? (int)v : def; } }
            catch { return def; }
        }
        public static void Set(string name, int value)
        {
            try { using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath)) k.SetValue(name, value, RegistryValueKind.DWord); } catch { }
        }
    }

    // ------------------------------------------------------------------ UI
    sealed class MainForm : Form
    {
        static readonly Color Bg = Color.FromArgb(14, 14, 16);
        static readonly Color Border = Color.FromArgb(40, 60, 40);
        static readonly Color Neon = Color.FromArgb(57, 255, 20);
        static readonly Color Warm = Color.FromArgb(255, 200, 40);
        static readonly Color Hot = Color.FromArgb(255, 60, 60);
        static readonly Color Dim = Color.FromArgb(130, 140, 130);

        CpuReader _cpu;
        readonly Button _pawnButton = new Button();
        DateTime _lastCpuRetry = DateTime.MinValue;
        readonly GpuReader _gpu;
        readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        readonly Font _labelFont = new Font("Segoe UI", 9f, FontStyle.Bold);
        readonly Font _valueFont = new Font("Segoe UI", 20f, FontStyle.Bold);
        readonly Font _detailFont = new Font("Segoe UI", 8f);
        readonly NotifyIcon _tray = new NotifyIcon();
        List<Reading> _rows = new List<Reading>();
        List<DiskInfo> _driveRows = new List<DiskInfo>();
        DiskReader _disks;
        bool _showDrives;
        ToolStripMenuItem _miDrives;
        readonly Font _driveFont = new Font("Segoe UI", 9f);
        readonly Font _driveValueFont = new Font("Segoe UI", 11f, FontStyle.Bold);
        Point _dragStart;
        bool _fahrenheit;
        ToolStripMenuItem _miTop, _miF, _miStartup;

        readonly int W, RowH, DetailH, Pad;
        readonly float S;
        int Sc(int v) { return (int)Math.Round(v * S); }

        public MainForm()
        {
            Text = "LiteTemp";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            BackColor = Bg;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            using (Graphics dg = CreateGraphics()) S = dg.DpiX / 96f;
            W = Sc(250); RowH = Sc(46); DetailH = Sc(14); Pad = Sc(10);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            _fahrenheit = Settings.Get("Fahrenheit", 0) == 1;
            TopMost = Settings.Get("TopMost", 1) == 1;
            Opacity = Settings.Get("Opacity", 95) / 100.0;

            _cpu = new CpuReader();
            _gpu = new GpuReader();
            _showDrives = Settings.Get("ShowDrives", 1) == 1;
            if (_showDrives) _disks = new DiskReader();

            _pawnButton.Text = "Install PawnIO for CPU temp";
            _pawnButton.FlatStyle = FlatStyle.Flat;
            _pawnButton.FlatAppearance.BorderColor = Neon;
            _pawnButton.ForeColor = Neon;
            _pawnButton.BackColor = Bg;
            _pawnButton.Font = _detailFont;
            _pawnButton.Cursor = Cursors.Hand;
            _pawnButton.TabStop = false;
            _pawnButton.Visible = false;
            _pawnButton.Click += delegate { InstallPawnIo(); };
            Controls.Add(_pawnButton);

            ContextMenuStrip menu = new ContextMenuStrip();
            _miTop = new ToolStripMenuItem("Always on top", null, delegate { TopMost = !TopMost; _miTop.Checked = TopMost; Settings.Set("TopMost", TopMost ? 1 : 0); }) { Checked = TopMost };
            _miF = new ToolStripMenuItem("Show °F", null, delegate { _fahrenheit = !_fahrenheit; _miF.Checked = _fahrenheit; Settings.Set("Fahrenheit", _fahrenheit ? 1 : 0); Invalidate(); }) { Checked = _fahrenheit };
            ToolStripMenuItem miRate = new ToolStripMenuItem("Refresh rate");
            foreach (int ms in new[] { 500, 1000, 2000, 5000 })
            {
                int m = ms;
                ToolStripMenuItem it = new ToolStripMenuItem(ms < 1000 ? "0.5 seconds" : (ms / 1000) + (ms == 1000 ? " second" : " seconds"));
                it.Click += delegate { _timer.Interval = m; Settings.Set("Interval", m); foreach (ToolStripMenuItem x in miRate.DropDownItems) x.Checked = x == it; };
                it.Checked = Settings.Get("Interval", 1000) == m;
                miRate.DropDownItems.Add(it);
            }
            ToolStripMenuItem miOpacity = new ToolStripMenuItem("Opacity");
            foreach (int op in new[] { 100, 95, 85, 75, 60 })
            {
                int o = op;
                ToolStripMenuItem it = new ToolStripMenuItem(op + "%");
                it.Click += delegate { Opacity = o / 100.0; Settings.Set("Opacity", o); foreach (ToolStripMenuItem x in miOpacity.DropDownItems) x.Checked = x == it; };
                it.Checked = Settings.Get("Opacity", 95) == o;
                miOpacity.DropDownItems.Add(it);
            }
            _miStartup = new ToolStripMenuItem("Start with Windows", null, delegate { ToggleStartup(); }) { Checked = StartupEnabled() };
            menu.Items.Add(_miTop);
            menu.Items.Add(_miF);
            menu.Items.Add(miRate);
            menu.Items.Add(miOpacity);
            _miDrives = new ToolStripMenuItem("Show drives", null, delegate { ToggleDrives(); }) { Checked = _showDrives };
            menu.Items.Add(_miDrives);
            menu.Items.Add(_miStartup);
            menu.Items.Add(new ToolStripMenuItem("Save drive report", null, delegate { SaveDriveReport(); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit", null, delegate { Close(); }));
            ContextMenuStrip = menu;

            _tray.Icon = Icon;
            _tray.Text = "LiteTemp";
            _tray.ContextMenuStrip = menu;
            _tray.Visible = true;
            _tray.MouseClick += delegate (object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Show(); Activate();
            };

            _timer.Interval = Settings.Get("Interval", 1000);
            _timer.Tick += delegate { Poll(); };
            Poll();
            _timer.Start();

            int sx = Settings.Get("X", int.MinValue), sy = Settings.Get("Y", int.MinValue);
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = sx == int.MinValue ? new Point(wa.Right - W - Sc(20), wa.Top + Sc(20)) : new Point(sx, sy);
            if (!IsOnScreen(Location)) Location = new Point(wa.Right - W - Sc(20), wa.Top + Sc(20));
        }

        static bool IsOnScreen(Point p)
        {
            foreach (Screen s in Screen.AllScreens) if (s.WorkingArea.Contains(p.X + 20, p.Y + 10)) return true;
            return false;
        }

        void Poll()
        {
            // Pick up the driver as soon as it is installed, without a restart of LiteTemp.
            if ((_cpu.DriverMissing || _cpu.DriverFailed) && (DateTime.UtcNow - _lastCpuRetry).TotalSeconds >= 3)
            {
                _lastCpuRetry = DateTime.UtcNow;
                if (PawnIo.IsInstalled()) { _cpu.Dispose(); _cpu = new CpuReader(); }
            }

            List<Reading> rows = new List<Reading>();
            Reading c = _cpu.Read();
            rows.Add(c);
            rows.AddRange(_gpu.Read());
            if (_gpu.Count == 0) rows.Add(new Reading { Label = "GPU", Note = "no NVIDIA or AMD GPU found" });
            _rows = rows;
            _driveRows = _disks != null ? _disks.Snapshot() : new List<DiskInfo>();

            int h = Pad;
            foreach (Reading r in _rows) h += RowH + (r.Detail != null ? DetailH : 0);
            _pawnButton.Visible = _cpu.DriverMissing;
            if (_cpu.DriverMissing)
            {
                _pawnButton.SetBounds(Pad, Pad + RowH - Sc(4), W - Pad * 2, Sc(26));
                h += PawnH;
            }
            if (_driveRows.Count > 0) h += DriveHeaderH + _driveRows.Count * DriveRowH;
            h += Pad - Sc(4);
            if (ClientSize.Width != W || ClientSize.Height != h) ClientSize = new Size(W, h);

            StringBuilder tip = new StringBuilder();
            foreach (Reading r in _rows)
            {
                if (tip.Length > 0) tip.Append('\n');
                tip.Append(r.Label.Length > 14 ? r.Label.Substring(0, 14) : r.Label).Append(' ').Append(Fmt(r.Value));
            }
            foreach (DiskInfo d in _driveRows)
                tip.Append('\n').Append(d.Letters.Length > 0 ? d.Letters : "Disk " + d.Number).Append(' ').Append(d.Asleep ? "asleep" : Fmt(d.Temp));
            string t = tip.ToString();
            _tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
            Invalidate();
        }

        string Fmt(float c)
        {
            if (float.IsNaN(c)) return "n/a";
            return _fahrenheit ? (c * 9 / 5 + 32).ToString("0") + "°F" : c.ToString("0") + "°C";
        }

        static Color ColorFor(float c)
        {
            if (float.IsNaN(c)) return Dim;
            if (c >= 85) return Hot;
            if (c >= 70) return Warm;
            return Neon;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (Pen p = new Pen(Border)) g.DrawRectangle(p, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);

            int y = Pad;
            bool first = true;
            foreach (Reading r in _rows)
            {
                if (!first) using (Pen p = new Pen(Color.FromArgb(32, 36, 32))) g.DrawLine(p, Pad, y - Sc(3), W - Pad, y - Sc(3));
                first = false;

                string label = r == _rows[0] ? "CPU" : "GPU";
                string sub = r == _rows[0] ? ShortCpu(_cpu.Name) : r.Label;
                TextRenderer.DrawText(g, label, _labelFont, new Point(Pad, y + Sc(4)), Dim);
                TextRenderer.DrawText(g, sub, _detailFont, new Rectangle(Pad, y + Sc(22), Sc(140), Sc(16)), Color.FromArgb(95, 105, 95), TextFormatFlags.EndEllipsis);

                if (r.Note != null && float.IsNaN(r.Value))
                {
                    TextRenderer.DrawText(g, r.Note, _detailFont, new Rectangle(W - Pad - Sc(150), y + Sc(6), Sc(150), Sc(32)), Warm,
                        TextFormatFlags.Right | TextFormatFlags.WordBreak);
                }
                else
                {
                    string v = Fmt(r.Value);
                    Size sz = TextRenderer.MeasureText(v, _valueFont);
                    TextRenderer.DrawText(g, v, _valueFont, new Point(W - Pad - sz.Width + Sc(6), y + Sc(2)), ColorFor(r.Value));
                }
                y += RowH;
                if (r == _rows[0] && _cpu.DriverMissing) y += PawnH;
                if (r.Detail != null)
                {
                    TextRenderer.DrawText(g, r.Detail, _detailFont, new Point(Pad, y - Sc(6)), Dim);
                    y += DetailH;
                }
            }

            if (_driveRows.Count > 0)
            {
                using (Pen p = new Pen(Color.FromArgb(32, 36, 32))) g.DrawLine(p, Pad, y - Sc(3), W - Pad, y - Sc(3));
                TextRenderer.DrawText(g, "DRIVES", _labelFont, new Point(Pad, y + Sc(2)), Dim);
                y += DriveHeaderH;
                foreach (DiskInfo d in _driveRows)
                {
                    string name = (d.Letters.Length > 0 ? d.Letters + "  " : "") + ShortDisk(d.Model);
                    TextRenderer.DrawText(g, name, _driveFont, new Rectangle(Pad, y + Sc(2), Sc(165), Sc(18)), Color.FromArgb(160, 170, 160), TextFormatFlags.EndEllipsis);
                    string v; Color col;
                    if (d.Asleep) { v = "asleep"; col = Dim; }
                    else { v = Fmt(d.Temp); col = DriveColor(d); }
                    Font f = d.Asleep ? _driveFont : _driveValueFont;
                    Size sz = TextRenderer.MeasureText(v, f);
                    TextRenderer.DrawText(g, v, f, new Point(W - Pad - sz.Width + Sc(4), y + (d.Asleep ? Sc(2) : 0)), col);
                    y += DriveRowH;
                }
            }
        }

        int PawnH { get { return Sc(28); } }

        // winget in a visible window so the user sees progress and any prompts; website if winget is absent.
        void InstallPawnIo()
        {
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo("where.exe", "winget") { CreateNoWindow = true, UseShellExecute = false }))
                {
                    p.WaitForExit(10000);
                    if (p.HasExited && p.ExitCode == 0)
                    {
                        Process.Start("cmd.exe", "/k winget install -e --id namazso.PawnIO");
                        return;
                    }
                }
            }
            catch { }
            try { Process.Start("explorer.exe", "https://pawnio.eu/"); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "LiteTemp"); }
        }

        int DriveHeaderH { get { return Sc(22); } }
        int DriveRowH { get { return Sc(22); } }

        static Color DriveColor(DiskInfo d)
        {
            if (float.IsNaN(d.Temp)) return Dim;
            float warn = d.Nvme ? 65 : 50, hot = d.Nvme ? 75 : 58;
            if (d.Temp >= hot) return Hot;
            if (d.Temp >= warn) return Warm;
            return Neon;
        }

        static string ShortDisk(string m)
        {
            foreach (string s in new[] { "Samsung SSD ", "SAMSUNG ", "Western Digital ", "WDC ", "Seagate ", "SOLIDIGM ", "Solidigm " })
                if (m.StartsWith(s, StringComparison.OrdinalIgnoreCase)) return (s.Trim() == "WDC" ? "WD " : s.Split(' ')[0].Substring(0, 1).ToUpper() + s.Split(' ')[0].Substring(1).ToLower() + " ") + m.Substring(s.Length);
            return m;
        }

        void SaveDriveReport()
        {
            try
            {
                Cursor = Cursors.WaitCursor;
                string text = DiskReader.Report();
                string path = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "litetemp-drives.txt");
                File.WriteAllText(path, text);
                Cursor = Cursors.Default;
                MessageBox.Show(this, "Saved to " + path, "LiteTemp");
            }
            catch (Exception ex) { Cursor = Cursors.Default; MessageBox.Show(this, ex.Message, "LiteTemp"); }
        }

        void ToggleDrives()
        {
            _showDrives = !_showDrives;
            _miDrives.Checked = _showDrives;
            Settings.Set("ShowDrives", _showDrives ? 1 : 0);
            if (_showDrives && _disks == null) _disks = new DiskReader();
            if (!_showDrives && _disks != null) { _disks.Dispose(); _disks = null; }
            Poll();
        }

        static string ShortCpu(string n)
        {
            n = n.Replace("AMD ", "").Replace("Intel(R) ", "").Replace("(R)", "").Replace("(TM)", "");
            int i = n.IndexOf(" with ", StringComparison.OrdinalIgnoreCase);
            if (i > 0) n = n.Substring(0, i);
            foreach (string s in new[] { " Processor", " CPU" }) n = n.Replace(s, "");
            int core = n.IndexOf("-Core");
            if (core > 0) { int sp = n.LastIndexOf(' ', core); if (sp > 0) n = n.Substring(0, sp); }
            return n.Trim();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) _dragStart = e.Location;
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
                Location = new Point(Location.X + e.X - _dragStart.X, Location.Y + e.Y - _dragStart.Y);
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { Settings.Set("X", Location.X); Settings.Set("Y", Location.Y); }
            base.OnMouseUp(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            _tray.Visible = false;
            _tray.Dispose();
            _cpu.Dispose();
            if (_disks != null) _disks.Dispose();
            _gpu.Dispose();
            base.OnFormClosed(e);
        }

        // Admin apps can't autostart from the Run key, so use a scheduled task at logon with highest privileges.
        const string TaskName = "LiteTemp";

        static int RunSchtasks(string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args) { CreateNoWindow = true, UseShellExecute = false };
                using (Process p = Process.Start(psi)) { p.WaitForExit(10000); return p.ExitCode; }
            }
            catch { return -1; }
        }

        static bool StartupEnabled() { return RunSchtasks("/Query /TN " + TaskName) == 0; }

        void ToggleStartup()
        {
            if (StartupEnabled()) RunSchtasks("/Delete /TN " + TaskName + " /F");
            else RunSchtasks("/Create /TN " + TaskName + " /TR \"\\\"" + Application.ExecutablePath + "\\\"\" /SC ONLOGON /RL HIGHEST /F");
            _miStartup.Checked = StartupEnabled();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (Mutex single = new Mutex(true, @"Local\LiteTemp.SingleInstance", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }
    }
}
