using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace XOutputAutoReconnect
{
    internal static class Program
    {
        private const string MutexName = "Global\\XOutputAutoReconnect_SingleInstance";

        [STAThread]
        private static void Main(string[] args)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    return;
                }

                bool startMinimized = false;
                foreach (string arg in args)
                {
                    if (string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "-m", StringComparison.OrdinalIgnoreCase))
                    {
                        startMinimized = true;
                    }
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new WatcherContext(startMinimized));
            }
        }
    }

    internal sealed class WatcherContext : ApplicationContext
    {
        private const int DebounceMs = 1000;
        private const int CooldownSeconds = 4;
        private const int RestartDelayMs = 350;
        private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "XOutputAutoReconnect";

        private readonly string _baseDir;
        private readonly string _xoutputExePath;
        private readonly string _logPath;
        private readonly HashSet<string> _knownGamepadVidPids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private readonly NotifyIcon _trayIcon;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _toggleEnabledItem;
        private readonly ToolStripMenuItem _toggleAutoStartItem;
        private readonly DeviceNotificationWindow _deviceWindow;
        private readonly System.Windows.Forms.Timer _debounceTimer;

        private bool _enabled = true;
        private bool _restarting = false;
        private DateTime _cooldownUntil = DateTime.MinValue;
        private int _reconnectCount = 0;
        private string _lastReason = "";

        public WatcherContext(bool startMinimized)
        {
            _baseDir = AppDomain.CurrentDomain.BaseDirectory;
            _xoutputExePath = Path.Combine(_baseDir, "XOutput.exe");
            _logPath = Path.Combine(_baseDir, "XOutputAutoReconnect.log");

            ScanAndCachePhysicalGamepads();

            _statusItem = new ToolStripMenuItem("Status: Waiting for controller events...") { Enabled = false };
            _toggleEnabledItem = new ToolStripMenuItem("Auto-Reconnect Enabled", null, OnToggleEnabled) { Checked = true };
            _toggleAutoStartItem = new ToolStripMenuItem("Start with Windows", null, OnToggleAutoStart)
            {
                Checked = IsAutoStartEnabled()
            };

            var menu = new ContextMenuStrip();
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Open XOutput", null, OnOpenXOutput));
            menu.Items.Add(new ToolStripMenuItem("Restart XOutput Now", null, OnManualRestart));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_toggleEnabledItem);
            menu.Items.Add(_toggleAutoStartItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit", null, OnExit));

            Icon icon = SystemIcons.Application;
            try
            {
                if (File.Exists(_xoutputExePath))
                {
                    icon = Icon.ExtractAssociatedIcon(_xoutputExePath) ?? SystemIcons.Application;
                }
            }
            catch { }

            _trayIcon = new NotifyIcon
            {
                Icon = icon,
                Text = "XOutput Auto-Reconnect (Active)",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += OnOpenXOutput;

            _debounceTimer = new System.Windows.Forms.Timer { Interval = DebounceMs };
            _debounceTimer.Tick += OnDebounceTimerTick;

            _deviceWindow = new DeviceNotificationWindow(OnHidDeviceChanged);

            Log("XOutputAutoReconnect started. Physical gamepads detected at startup: " +
                (_knownGamepadVidPids.Count > 0 ? string.Join(", ", _knownGamepadVidPids) : "(none)"));

            // Launch XOutput automatically if it is not already running.
            if (!IsXOutputRunning() && File.Exists(_xoutputExePath))
            {
                _cooldownUntil = DateTime.UtcNow.AddSeconds(CooldownSeconds);
                StartXOutput(startMinimized);
            }
        }

        private void OnHidDeviceChanged(bool arrived, string devicePath)
        {
            if (!_enabled || string.IsNullOrEmpty(devicePath))
            {
                return;
            }

            if (IsVirtualOrIgnoredDevice(devicePath))
            {
                return;
            }

            if (arrived)
            {
                if (!IsPathPhysicalGamepad(devicePath))
                {
                    return;
                }

                if (DateTime.UtcNow < _cooldownUntil)
                {
                    Log("Ignored arrival event during cooldown: " + devicePath);
                    return;
                }

                Log("Controller reconnected: " + devicePath);
                _lastReason = "Controller reconnected";
                _debounceTimer.Stop();
                _debounceTimer.Start();
            }
            else
            {
                string vidPid = ExtractVidPid(devicePath);
                if (!string.IsNullOrEmpty(vidPid) && _knownGamepadVidPids.Contains(vidPid))
                {
                    Log("Controller disconnected: " + devicePath);
                }
            }
        }

        private void OnDebounceTimerTick(object sender, EventArgs e)
        {
            _debounceTimer.Stop();

            if (!_enabled || _restarting)
            {
                return;
            }

            if (!IsXOutputRunning())
            {
                Log("XOutput is not running; skipping restart.");
                return;
            }

            if (!HasAnyPhysicalGamepadConnected())
            {
                Log("No physical controller connected after debounce; skipping restart.");
                return;
            }

            RestartXOutput(minimized: true, reason: _lastReason);
        }

        private void RestartXOutput(bool minimized, string reason)
        {
            if (_restarting)
            {
                return;
            }

            if (!File.Exists(_xoutputExePath))
            {
                Log("ERROR: XOutput.exe not found at " + _xoutputExePath);
                return;
            }

            _restarting = true;
            _cooldownUntil = DateTime.UtcNow.AddSeconds(CooldownSeconds);

            try
            {
                Log("Restarting XOutput (" + reason + ")...");
                Process[] procs = Process.GetProcessesByName("XOutput");
                foreach (Process proc in procs)
                {
                    try
                    {
                        proc.Kill();
                        proc.WaitForExit(3000);
                    }
                    catch (Exception ex)
                    {
                        Log("Failed to stop XOutput process (PID " + proc.Id + "): " + ex.Message);
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                }

                Thread.Sleep(RestartDelayMs);
                StartXOutput(minimized);

                _reconnectCount++;
                string timeStr = DateTime.Now.ToString("HH:mm:ss");
                _statusItem.Text = string.Format("Last reconnect: {0} ({1}x)", timeStr, _reconnectCount);
                _trayIcon.Text = string.Format("XOutput Auto-Reconnect ({0}x)", _reconnectCount);
                Log("XOutput restarted successfully.");
            }
            catch (Exception ex)
            {
                Log("ERROR restarting XOutput: " + ex.Message);
            }
            finally
            {
                _cooldownUntil = DateTime.UtcNow.AddSeconds(CooldownSeconds);
                _restarting = false;
            }
        }

        private void StartXOutput(bool minimized)
        {
            var psi = new ProcessStartInfo
            {
                FileName = _xoutputExePath,
                WorkingDirectory = _baseDir,
                Arguments = minimized ? "--minimized" : "",
                UseShellExecute = true
            };
            Process.Start(psi);
        }

        private static bool IsXOutputRunning()
        {
            Process[] procs = Process.GetProcessesByName("XOutput");
            bool running = procs.Length > 0;
            foreach (Process p in procs)
            {
                p.Dispose();
            }
            return running;
        }

        private void OnOpenXOutput(object sender, EventArgs e)
        {
            if (!File.Exists(_xoutputExePath))
            {
                return;
            }

            if (IsXOutputRunning())
            {
                RestartXOutput(minimized: false, reason: "Open XOutput window");
            }
            else
            {
                _cooldownUntil = DateTime.UtcNow.AddSeconds(CooldownSeconds);
                StartXOutput(minimized: false);
            }
        }

        private void OnManualRestart(object sender, EventArgs e)
        {
            RestartXOutput(minimized: true, reason: "Manual restart from tray");
        }

        private void OnToggleEnabled(object sender, EventArgs e)
        {
            _enabled = !_enabled;
            _toggleEnabledItem.Checked = _enabled;
            _trayIcon.Text = _enabled ? "XOutput Auto-Reconnect (Active)" : "XOutput Auto-Reconnect (Paused)";
            Log("Auto-Reconnect set to: " + (_enabled ? "Active" : "Paused"));
        }

        private void OnToggleAutoStart(object sender, EventArgs e)
        {
            try
            {
                bool enable = !IsAutoStartEnabled();
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true))
                {
                    if (key != null)
                    {
                        if (enable)
                        {
                            string exePath = Application.ExecutablePath;
                            key.SetValue(RunValueName, "\"" + exePath + "\" --minimized");
                        }
                        else
                        {
                            key.DeleteValue(RunValueName, false);
                        }
                    }
                }
                _toggleAutoStartItem.Checked = IsAutoStartEnabled();
                Log("Start with Windows set to: " + _toggleAutoStartItem.Checked);
            }
            catch (Exception ex)
            {
                Log("Failed to update Start with Windows setting: " + ex.Message);
            }
        }

        private static bool IsAutoStartEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false))
                {
                    return key != null && key.GetValue(RunValueName) != null;
                }
            }
            catch
            {
                return false;
            }
        }

        private void OnExit(object sender, EventArgs e)
        {
            _debounceTimer.Stop();
            _debounceTimer.Dispose();
            _deviceWindow.Dispose();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            Log("XOutputAutoReconnect exited.");
            ExitThread();
        }

        private static bool IsVirtualOrIgnoredDevice(string devicePath)
        {
            string upper = devicePath.ToUpperInvariant();
            return upper.Contains("IG_") ||
                   upper.Contains("VID_045E&PID_028E") ||
                   upper.Contains("VID_054C&PID_05C4") ||
                   upper.Contains("SYNTHETIC") ||
                   upper.Contains("VIGEM");
        }

        private static string ExtractVidPid(string devicePath)
        {
            Match m = Regex.Match(devicePath, @"VID_[0-9A-Fa-f]{4}&PID_[0-9A-Fa-f]{4}", RegexOptions.IgnoreCase);
            return m.Success ? m.Value.ToUpperInvariant() : null;
        }

        private void ScanAndCachePhysicalGamepads()
        {
            foreach (string path in GetConnectedPhysicalGamepadPaths())
            {
                string vidPid = ExtractVidPid(path);
                if (!string.IsNullOrEmpty(vidPid))
                {
                    _knownGamepadVidPids.Add(vidPid);
                }
            }
        }

        private bool IsPathPhysicalGamepad(string devicePath)
        {
            string normalizedTarget = NormalizePath(devicePath);
            foreach (string path in GetConnectedPhysicalGamepadPaths())
            {
                string vidPid = ExtractVidPid(path);
                if (!string.IsNullOrEmpty(vidPid))
                {
                    _knownGamepadVidPids.Add(vidPid);
                }
                if (string.Equals(NormalizePath(path), normalizedTarget, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // Fallback: match VID&PID previously seen as a physical gamepad.
            string targetVidPid = ExtractVidPid(devicePath);
            return !string.IsNullOrEmpty(targetVidPid) && _knownGamepadVidPids.Contains(targetVidPid);
        }

        private bool HasAnyPhysicalGamepadConnected()
        {
            return GetConnectedPhysicalGamepadPaths().Count > 0;
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string p = path.Trim();
            if (p.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                p = @"\\?\" + p.Substring(4);
            }
            return p;
        }

        private static List<string> GetConnectedPhysicalGamepadPaths()
        {
            var result = new List<string>();
            uint deviceCount = 0;
            uint structSize = (uint)Marshal.SizeOf(typeof(NativeMethods.RAWINPUTDEVICELIST));

            if (NativeMethods.GetRawInputDeviceList(IntPtr.Zero, ref deviceCount, structSize) != 0 || deviceCount == 0)
            {
                return result;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)(deviceCount * structSize));
            try
            {
                uint count = NativeMethods.GetRawInputDeviceList(buffer, ref deviceCount, structSize);
                if (count == uint.MaxValue)
                {
                    return result;
                }

                for (int i = 0; i < count; i++)
                {
                    IntPtr itemPtr = new IntPtr(buffer.ToInt64() + i * structSize);
                    var item = (NativeMethods.RAWINPUTDEVICELIST)Marshal.PtrToStructure(itemPtr, typeof(NativeMethods.RAWINPUTDEVICELIST));
                    if (item.dwType != NativeMethods.RIM_TYPEHID)
                    {
                        continue;
                    }

                    var info = new NativeMethods.RID_DEVICE_INFO();
                    info.cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.RID_DEVICE_INFO));
                    uint infoSize = info.cbSize;

                    if (NativeMethods.GetRawInputDeviceInfo(item.hDevice, NativeMethods.RIDI_DEVICEINFO, ref info, ref infoSize) == uint.MaxValue)
                    {
                        continue;
                    }

                    // Generic Desktop (0x01): Joystick (0x04) or Gamepad (0x05)
                    if (info.hid.usUsagePage != 0x01 || (info.hid.usUsage != 0x04 && info.hid.usUsage != 0x05))
                    {
                        continue;
                    }

                    uint nameLen = 0;
                    NativeMethods.GetRawInputDeviceInfo(item.hDevice, NativeMethods.RIDI_DEVICENAME, IntPtr.Zero, ref nameLen);
                    if (nameLen == 0)
                    {
                        continue;
                    }

                    IntPtr nameBuf = Marshal.AllocHGlobal((int)(nameLen * 2));
                    try
                    {
                        if (NativeMethods.GetRawInputDeviceInfo(item.hDevice, NativeMethods.RIDI_DEVICENAME, nameBuf, ref nameLen) != uint.MaxValue)
                        {
                            string devName = Marshal.PtrToStringUni(nameBuf);
                            if (!string.IsNullOrEmpty(devName) && !IsVirtualOrIgnoredDevice(devName))
                            {
                                result.Add(devName);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(nameBuf);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return result;
        }

        private void Log(string message)
        {
            try
            {
                string line = string.Format("{0:yyyy-MM-dd HH:mm:ss.fff} {1}{2}", DateTime.Now, message, Environment.NewLine);
                File.AppendAllText(_logPath, line);
            }
            catch { }
        }
    }

    internal sealed class DeviceNotificationWindow : NativeWindow, IDisposable
    {
        private static readonly Guid GuidDevInterfaceHid = new Guid("4D1E55B2-F16F-11CF-88CB-001111000030");
        private readonly Action<bool, string> _onDeviceChanged;
        private IntPtr _notificationHandle = IntPtr.Zero;

        public DeviceNotificationWindow(Action<bool, string> onDeviceChanged)
        {
            _onDeviceChanged = onDeviceChanged;
            CreateHandle(new CreateParams());
            RegisterHidNotification();
        }

        private void RegisterHidNotification()
        {
            var filter = new NativeMethods.DEV_BROADCAST_DEVICEINTERFACE
            {
                dbcc_size = Marshal.SizeOf(typeof(NativeMethods.DEV_BROADCAST_DEVICEINTERFACE)),
                dbcc_devicetype = NativeMethods.DBT_DEVTYP_DEVICEINTERFACE,
                dbcc_reserved = 0,
                dbcc_classguid = GuidDevInterfaceHid
            };

            IntPtr buffer = Marshal.AllocHGlobal(filter.dbcc_size);
            try
            {
                Marshal.StructureToPtr(filter, buffer, false);
                _notificationHandle = NativeMethods.RegisterDeviceNotification(
                    Handle,
                    buffer,
                    NativeMethods.DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_DEVICECHANGE && m.LParam != IntPtr.Zero)
            {
                int eventCode = m.WParam.ToInt32();
                if (eventCode == NativeMethods.DBT_DEVICEARRIVAL ||
                    eventCode == NativeMethods.DBT_DEVICEREMOVECOMPLETE)
                {
                    int devType = Marshal.ReadInt32(m.LParam, 4);
                    if (devType == NativeMethods.DBT_DEVTYP_DEVICEINTERFACE)
                    {
                        IntPtr namePtr = new IntPtr(m.LParam.ToInt64() + 28);
                        string devicePath = Marshal.PtrToStringUni(namePtr);
                        _onDeviceChanged(eventCode == NativeMethods.DBT_DEVICEARRIVAL, devicePath);
                    }
                }
            }

            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (_notificationHandle != IntPtr.Zero)
            {
                NativeMethods.UnregisterDeviceNotification(_notificationHandle);
                _notificationHandle = IntPtr.Zero;
            }
            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
    }

    internal static class NativeMethods
    {
        public const int WM_DEVICECHANGE = 0x0219;
        public const int DBT_DEVICEARRIVAL = 0x8000;
        public const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
        public const int DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;
        public const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

        public const uint RIM_TYPEHID = 2;
        public const uint RIDI_DEVICENAME = 0x20000007;
        public const uint RIDI_DEVICEINFO = 0x2000000B;

        [StructLayout(LayoutKind.Sequential)]
        public struct DEV_BROADCAST_DEVICEINTERFACE
        {
            public int dbcc_size;
            public int dbcc_devicetype;
            public int dbcc_reserved;
            public Guid dbcc_classguid;
            public short dbcc_name;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTDEVICELIST
        {
            public IntPtr hDevice;
            public uint dwType;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct RID_DEVICE_INFO
        {
            [FieldOffset(0)]
            public uint cbSize;
            [FieldOffset(4)]
            public uint dwType;
            [FieldOffset(8)]
            public RID_DEVICE_INFO_MOUSE mouse;
            [FieldOffset(8)]
            public RID_DEVICE_INFO_KEYBOARD keyboard;
            [FieldOffset(8)]
            public RID_DEVICE_INFO_HID hid;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RID_DEVICE_INFO_MOUSE
        {
            public uint dwId;
            public uint dwNumberOfButtons;
            public uint dwSampleRate;
            public bool fHasHorizontalWheel;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RID_DEVICE_INFO_KEYBOARD
        {
            public uint dwType;
            public uint dwSubType;
            public uint dwKeyboardMode;
            public uint dwNumberOfFunctionKeys;
            public uint dwNumberOfIndicators;
            public uint dwNumberOfKeysTotal;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RID_DEVICE_INFO_HID
        {
            public uint dwVendorId;
            public uint dwProductId;
            public uint dwVersionNumber;
            public ushort usUsagePage;
            public ushort usUsage;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr RegisterDeviceNotification(IntPtr hRecipient, IntPtr notificationFilter, int flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnregisterDeviceNotification(IntPtr handle);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetRawInputDeviceList(IntPtr pRawInputDeviceList, ref uint puiNumDevices, uint cbSize);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, ref RID_DEVICE_INFO pData, ref uint pcbSize);
    }
}
