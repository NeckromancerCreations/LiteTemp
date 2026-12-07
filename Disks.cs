// LiteTemp drive temperatures.
// NVMe and modern SATA: IOCTL_STORAGE_QUERY_PROPERTY (StorageDeviceTemperatureProperty).
// SATA fallback: ATA SMART READ DATA through IOCTL_ATA_PASS_THROUGH (attribute 194 / 190).
// USB enclosures: the same SMART read wrapped in SCSI ATA PASS THROUGH (16) (SAT).
// Spun down hard drives are detected first (ATA CHECK POWER MODE) and left asleep.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LiteTemp
{
    sealed class DiskInfo
    {
        public int Number;
        public string Model = "Drive";
        public string Letters = "";
        public int BusType;
        public float Temp = float.NaN;
        public bool Asleep;
        public bool Nvme { get { return BusType == 17; } }
        public bool Usb { get { return BusType == 7; } }
        public bool EverRead;   // a temp source worked at least once
        public int Method;      // 0 unknown, 1 storage property, 2 ATA SMART, 3 SAT SMART, -1 none
    }

    sealed class DiskReader : IDisposable
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr overlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern uint GetDriveType(string root);

        const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        const uint IOCTL_ATA_PASS_THROUGH = 0x0004D02C;
        const uint IOCTL_SCSI_PASS_THROUGH = 0x0004D004;
        const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
        const uint GENERIC_RW = 0xC0000000;

        readonly object _lock = new object();
        List<DiskInfo> _disks = new List<DiskInfo>();
        Thread _thread;
        volatile bool _stop;
        public volatile int IntervalMs = 10000;
        readonly AutoResetEvent _wake = new AutoResetEvent(false);
        [ThreadStatic] static StringBuilder _log;
        static void L(string m) { if (_log != null) _log.AppendLine(m); }
        static string Err() { return " (err " + Marshal.GetLastWin32Error() + ")"; }

        // Full diagnostic pass for the "Save drive report" menu item.
        public static string Report()
        {
            _log = new StringBuilder();
            try
            {
                L("LiteTemp drive report " + DateTime.Now);
                DiskReader tmp = new DiskReader(false);
                List<DiskInfo> disks = tmp.Enumerate(null);
                L("Physical drives found: " + disks.Count);
                foreach (DiskInfo d in disks)
                {
                    L("");
                    L("PhysicalDrive" + d.Number + "  model=[" + d.Model + "]  bus=" + d.BusType + "  letters=[" + d.Letters + "]");
                    tmp.Update(d, true);
                    L("  result: temp=" + d.Temp + " asleep=" + d.Asleep + " method=" + d.Method);
                }
            }
            catch (Exception ex) { L("EXCEPTION: " + ex); }
            string r = _log.ToString();
            _log = null;
            return r;
        }

        DiskReader(bool start) { }

        public DiskReader()
        {
            _thread = new Thread(Loop) { IsBackground = true, Name = "LiteTemp disks", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }

        public List<DiskInfo> Snapshot()
        {
            lock (_lock)
            {
                List<DiskInfo> l = new List<DiskInfo>();
                foreach (DiskInfo d in _disks)
                    if (d.EverRead || d.Asleep) l.Add(d);
                return l;
            }
        }

        public void PollNow() { _wake.Set(); }

        void Loop()
        {
            List<DiskInfo> disks = null;
            int rescan = 0;
            while (!_stop)
            {
                try
                {
                    if (disks == null || rescan <= 0)
                    {
                        disks = Enumerate(disks);
                        rescan = 6; // rescan for new drives about once a minute
                    }
                    rescan--;
                    foreach (DiskInfo d in disks)
                    {
                        if (_stop) break;
                        try { Update(d, false); } catch { }
                    }
                    lock (_lock) _disks = disks;
                }
                catch { }
                _wake.WaitOne(IntervalMs);
            }
        }

        // ---------------------------------------------------------------- enumeration
        List<DiskInfo> Enumerate(List<DiskInfo> previous)
        {
            Dictionary<int, StringBuilder> letters = new Dictionary<int, StringBuilder>();
            for (char c = 'C'; c <= 'Z'; c++)
            {
                uint type = GetDriveType(c + @":\");
                if (type != 2 && type != 3) continue; // removable or fixed only
                using (SafeFileHandle h = CreateFile(@"\\.\" + c + ":", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    byte[] o = new byte[256];
                    int r;
                    if (!DeviceIoControl(h, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, o, o.Length, out r, IntPtr.Zero) || r < 32) continue;
                    int n = BitConverter.ToInt32(o, 0);
                    for (int i = 0; i < n && 8 + i * 24 + 4 <= r; i++)
                    {
                        int disk = BitConverter.ToInt32(o, 8 + i * 24);
                        StringBuilder sb;
                        if (!letters.TryGetValue(disk, out sb)) letters[disk] = sb = new StringBuilder();
                        if (sb.ToString().IndexOf(c) < 0) { if (sb.Length > 0) sb.Append(' '); sb.Append(c).Append(':'); }
                    }
                }
            }

            List<DiskInfo> list = new List<DiskInfo>();
            for (int i = 0; i < 32; i++)
            {
                using (SafeFileHandle h = CreateFile(@"\\.\PhysicalDrive" + i, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) { int e = Marshal.GetLastWin32Error(); if (e != 2) L("PhysicalDrive" + i + " open failed (err " + e + ")"); continue; }
                    DiskInfo d = null;
                    if (previous != null) foreach (DiskInfo p in previous) if (p.Number == i) d = p;
                    if (d == null) d = new DiskInfo { Number = i };
                    ReadDescriptor(h, d);
                    StringBuilder sb;
                    d.Letters = letters.TryGetValue(i, out sb) ? sb.ToString() : "";
                    list.Add(d);
                }
            }
            return list;
        }

        static byte[] PropertyQuery(int propertyId)
        {
            byte[] q = new byte[12];
            BitConverter.GetBytes(propertyId).CopyTo(q, 0); // QueryType 0 = standard
            return q;
        }

        static void ReadDescriptor(SafeFileHandle h, DiskInfo d)
        {
            byte[] o = new byte[1024];
            int r;
            if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, PropertyQuery(0), 12, o, o.Length, out r, IntPtr.Zero) || r < 32) return;
            int vendorOff = BitConverter.ToInt32(o, 12);
            int productOff = BitConverter.ToInt32(o, 16);
            d.BusType = BitConverter.ToInt32(o, 28);
            string vendor = AsciiZ(o, vendorOff, r).Trim();
            string product = AsciiZ(o, productOff, r).Trim();
            string model = product;
            if (vendor.Length > 0 && !product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase) && !IsGenericVendor(vendor))
                model = vendor + " " + product;
            model = model.Replace("_", " ").Trim();
            if (model.Length > 0) d.Model = model;
        }

        static bool IsGenericVendor(string v)
        {
            v = v.ToUpperInvariant();
            return v == "ATA" || v == "NVME" || v == "SCSI" || v == "USB";
        }

        static string AsciiZ(byte[] b, int off, int max)
        {
            if (off <= 0 || off >= max) return "";
            int end = off;
            while (end < max && b[end] != 0) end++;
            return Encoding.ASCII.GetString(b, off, end - off);
        }

        // ---------------------------------------------------------------- reading
        void Update(DiskInfo d, bool all)
        {
            if (d.Method == -1 && !all) return;
            SafeFileHandle h = CreateFile(@"\\.\PhysicalDrive" + d.Number, GENERIC_RW, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) { L("  open read/write failed" + Err()); h = CreateFile(@"\\.\PhysicalDrive" + d.Number, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); }
            using (h)
            {
                if (h.IsInvalid) { L("  open failed" + Err()); return; }
                if (all)
                {
                    L("  ATA power mode: " + AtaPowerMode(h));
                    L("  SAT power mode: " + SatPowerMode(h));
                    L("  storage property temp: " + StorageTemp(h));
                    L("  ATA SMART temp: " + AtaSmartTemp(h));
                    L("  SAT SMART temp: " + SatSmartTemp(h));
                    d.Method = 0;
                }

                // Leave spun down hard drives alone.
                if (!d.Nvme)
                {
                    int pm = d.Usb ? SatPowerMode(h) : AtaPowerMode(h);
                    if (pm == 0x00 || pm == 0x01) { d.Asleep = true; d.Temp = float.NaN; return; }
                }
                d.Asleep = false;

                float t = float.NaN;
                if (d.Method == 0 || d.Method == 1)
                {
                    t = StorageTemp(h);
                    if (!float.IsNaN(t)) d.Method = 1;
                }
                if (float.IsNaN(t) && !d.Usb && (d.Method == 0 || d.Method == 2))
                {
                    t = AtaSmartTemp(h);
                    if (!float.IsNaN(t)) d.Method = 2;
                }
                if (float.IsNaN(t) && !d.Nvme && (d.Method == 0 || d.Method == 3))
                {
                    t = SatSmartTemp(h);
                    if (!float.IsNaN(t)) d.Method = 3;
                }

                if (!float.IsNaN(t)) { d.Temp = t; d.EverRead = true; }
                else if (!d.EverRead) d.Method = -1; // never worked, stop asking this drive
                else d.Temp = float.NaN;
            }
        }

        static float StorageTemp(SafeFileHandle h)
        {
            byte[] o = new byte[1024];
            int r;
            if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, PropertyQuery(52), 12, o, o.Length, out r, IntPtr.Zero)) { L("    temp property ioctl failed" + Err()); return float.NaN; }
            L("    temp property returned " + r + " bytes: " + Hex(o, 0, Math.Min(r, 48)));
            if (r < 40) return float.NaN;
            int count = BitConverter.ToUInt16(o, 12);
            if (count < 1) return float.NaN;
            short t = BitConverter.ToInt16(o, 24 + 2); // TemperatureInfo[0].Temperature
            return t > 0 && t < 120 ? t : float.NaN;
        }

        // ATA_PASS_THROUGH_EX (x64): header 48 bytes, data buffer follows.
        static byte[] AtaRequest(byte[] taskFile, int dataLen, bool dataIn)
        {
            byte[] b = new byte[48 + dataLen];
            BitConverter.GetBytes((ushort)48).CopyTo(b, 0);
            ushort flags = 0x01; // DRDY required
            if (dataIn && dataLen > 0) flags |= 0x02;
            BitConverter.GetBytes(flags).CopyTo(b, 2);
            BitConverter.GetBytes(dataLen).CopyTo(b, 8);
            BitConverter.GetBytes(5).CopyTo(b, 12); // timeout seconds
            BitConverter.GetBytes((long)(dataLen > 0 ? 48 : 0)).CopyTo(b, 24);
            Array.Copy(taskFile, 0, b, 40, 8);
            return b;
        }

        static readonly byte[] SmartReadTf = { 0xD0, 0x01, 0x01, 0x4F, 0xC2, 0xA0, 0xB0, 0x00 };
        static readonly byte[] CheckPowerTf = { 0x00, 0x00, 0x00, 0x00, 0x00, 0xA0, 0xE5, 0x00 };

        static int AtaPowerMode(SafeFileHandle h)
        {
            byte[] b = AtaRequest(CheckPowerTf, 0, false);
            int r;
            if (!DeviceIoControl(h, IOCTL_ATA_PASS_THROUGH, b, b.Length, b, b.Length, out r, IntPtr.Zero)) { L("    ATA power ioctl failed" + Err()); return -1; }
            L("    ATA power taskfile: " + Hex(b, 40, 8));
            if ((b[40 + 6] & 0x01) != 0) return -1; // error bit in status
            return b[40 + 1]; // sector count register: 0x00 standby, 0x80 idle, 0xFF active
        }

        static float AtaSmartTemp(SafeFileHandle h)
        {
            byte[] b = AtaRequest(SmartReadTf, 512, true);
            int r;
            if (!DeviceIoControl(h, IOCTL_ATA_PASS_THROUGH, b, b.Length, b, b.Length, out r, IntPtr.Zero)) { L("    ATA SMART ioctl failed" + Err()); return float.NaN; }
            L("    ATA SMART returned " + r + " bytes, taskfile " + Hex(b, 40, 8) + ", data " + Hex(b, 48, 48));
            if (r < 48 + 362) return float.NaN;
            return ParseSmart(b, 48);
        }

        // SCSI_PASS_THROUGH (x64): 56 byte header, sense at 56 (32), data at 88.
        const int SptSense = 56, SptData = 88;

        static byte[] SatRequest(byte[] cdb, int dataLen)
        {
            byte[] b = new byte[SptData + dataLen];
            BitConverter.GetBytes((ushort)56).CopyTo(b, 0);
            b[6] = 16;   // CdbLength
            b[7] = 32;   // SenseInfoLength
            b[8] = 1;    // SCSI_IOCTL_DATA_IN
            BitConverter.GetBytes(dataLen).CopyTo(b, 12);
            BitConverter.GetBytes(5).CopyTo(b, 16);
            BitConverter.GetBytes((long)(dataLen > 0 ? SptData : 0)).CopyTo(b, 24);
            BitConverter.GetBytes(SptSense).CopyTo(b, 32);
            Array.Copy(cdb, 0, b, 36, 16);
            return b;
        }

        static int SatPowerMode(SafeFileHandle h)
        {
            byte[] cdb = new byte[16];
            cdb[0] = 0x85;
            cdb[1] = 3 << 1;      // protocol: non data
            cdb[2] = 0x20;        // CK_COND: return the task file in sense data
            cdb[13] = 0xA0;
            cdb[14] = 0xE5;       // CHECK POWER MODE
            byte[] b = SatRequest(cdb, 0);
            b[8] = 2;             // no data transfer
            int r;
            if (!DeviceIoControl(h, IOCTL_SCSI_PASS_THROUGH, b, b.Length, b, b.Length, out r, IntPtr.Zero)) { L("    SAT power ioctl failed" + Err()); return -1; }
            L("    SAT power status " + b[2] + " sense " + Hex(b, SptSense, 24));
            // Descriptor format sense (0x72) with ATA Status Return descriptor (0x09).
            if ((b[SptSense] & 0x7F) != 0x72) return -1;
            int addLen = b[SptSense + 7];
            for (int p = SptSense + 8; p + 13 < SptSense + 8 + addLen && p + 13 < b.Length; p += 2 + b[p + 1])
            {
                if (b[p] == 0x09) return b[p + 5]; // count field
                if (b[p + 1] == 0) break;
            }
            return -1;
        }

        static float SatSmartTemp(SafeFileHandle h)
        {
            byte[] cdb = new byte[16];
            cdb[0] = 0x85;
            cdb[1] = 4 << 1;      // protocol: PIO data in
            cdb[2] = 0x0E;        // T_DIR in, BYT_BLOK, T_LENGTH in sector count
            cdb[4] = 0xD0;        // features: SMART READ DATA
            cdb[6] = 0x01;        // sector count
            cdb[8] = 0x01;
            cdb[10] = 0x4F;
            cdb[12] = 0xC2;
            cdb[13] = 0xA0;
            cdb[14] = 0xB0;       // SMART
            byte[] b = SatRequest(cdb, 512);
            int r;
            if (!DeviceIoControl(h, IOCTL_SCSI_PASS_THROUGH, b, b.Length, b, b.Length, out r, IntPtr.Zero)) { L("    SAT SMART ioctl failed" + Err()); return float.NaN; }
            L("    SAT SMART status " + b[2] + " returned " + r + " sense " + Hex(b, SptSense, 16) + " data " + Hex(b, SptData, 48));
            if (b[2] != 0) return float.NaN; // ScsiStatus not GOOD
            return ParseSmart(b, SptData);
        }

        static string Hex(byte[] b, int off, int len)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = off; i < off + len && i < b.Length; i++) sb.Append(b[i].ToString("X2")).Append(' ');
            return sb.ToString().TrimEnd();
        }

        static float ParseSmart(byte[] b, int off)
        {
            float alt = float.NaN;
            for (int i = 0; i < 30; i++)
            {
                int a = off + 2 + i * 12;
                if (a + 12 > b.Length) break;
                byte id = b[a];
                int raw = b[a + 5];
                if (id == 194 && raw > 0 && raw < 100) return raw;
                if (id == 190 && raw > 0 && raw < 100) alt = raw;
            }
            return alt;
        }

        public void Dispose()
        {
            _stop = true;
            _wake.Set();
        }
    }
}
