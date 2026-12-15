/*
DS4Windows
Copyright (C) 2023  Travis Nickles

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using DS4Windows;

namespace DS4WinWPF.DS4Control
{
    /// <summary>
    /// Listens passively via Win32 Raw Input (RIDEV_INPUTSINK) for the DualSense / DualSense Edge
    /// Mute button while DS4Windows is temporarily paused by an AutoProfile rule.
    /// Does not open an exclusive HID handle so native DualSense games keep full access.
    /// </summary>
    [SuppressUnmanagedCodeSecurity]
    public sealed class MuteRawInputWatcher : IDisposable
    {
        private const int WM_INPUT = 0x00FF;
        private const uint RID_INPUT = 0x10000003;
        private const uint RIDI_DEVICEINFO = 0x2000000b;
        private const uint RIM_TYPEHID = 2;
        private const uint RIDEV_REMOVE = 0x00000001;
        private const uint RIDEV_INPUTSINK = 0x00000100;

        private const ushort HID_USAGE_PAGE_GENERIC = 0x01;
        private const ushort HID_USAGE_GENERIC_JOYSTICK = 0x04;
        private const ushort HID_USAGE_GENERIC_GAMEPAD = 0x05;

        private const uint SONY_VID = 0x054C;
        private const uint DUALSENSE_PID = 0x0CE6;
        private const uint DUALSENSE_EDGE_PID = 0x0DF2;

        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const ushort VK_TAB = 0x09;
        private const ushort VK_LMENU = 0xA4;
        private const int SW_MINIMIZE = 6;
        private const uint WM_SYSCOMMAND = 0x0112;
        private const int SC_MINIMIZE = 0xF020;

        private const long ARM_DELAY_MS = 350;
        private const long TRIGGER_COOLDOWN_MS = 750;

        private HwndSource hwndSource;
        private bool isRunning;
        private uint targetGamePid;
        private TurnOffAltTabButton activeTriggerButton = TurnOffAltTabButton.Mute;
        private Action onMuteSwitchCompleted;
        private byte[] rawDataBuffer = new byte[256];
        private readonly Dictionary<IntPtr, bool> dualSenseDeviceCache = new Dictionary<IntPtr, bool>();

        private readonly Stopwatch activeStopwatch = new Stopwatch();
        private long lastTriggerElapsedMs = -TRIGGER_COOLDOWN_MS;
        private bool prevMutePressed;
        private bool seenReleased;
        private bool loggedFirstPacket;
        private int switchInFlight;

        public bool IsRunning => isRunning;

        /// <summary>
        /// Must be called on the WPF UI thread.
        /// </summary>
        public void Start(uint gamePid, TurnOffAltTabButton triggerButton, Action onSwitchCompleted)
        {
            if (triggerButton == TurnOffAltTabButton.None)
            {
                Stop();
                return;
            }

            if (isRunning)
            {
                targetGamePid = gamePid;
                activeTriggerButton = triggerButton;
                onMuteSwitchCompleted = onSwitchCompleted;
                prevMutePressed = false;
                seenReleased = false;
                loggedFirstPacket = false;
                lastTriggerElapsedMs = -TRIGGER_COOLDOWN_MS;
                Interlocked.Exchange(ref switchInFlight, 0);
                activeStopwatch.Restart();
                AppLogger.LogToGui($"Alt+Tab watcher re-armed ({triggerButton}) for PID {gamePid}", false);
                return;
            }

            targetGamePid = gamePid;
            activeTriggerButton = triggerButton;
            onMuteSwitchCompleted = onSwitchCompleted;
            dualSenseDeviceCache.Clear();
            prevMutePressed = false;
            seenReleased = false;
            loggedFirstPacket = false;
            lastTriggerElapsedMs = -TRIGGER_COOLDOWN_MS;
            Interlocked.Exchange(ref switchInFlight, 0);
            activeStopwatch.Restart();

            try
            {
                HwndSourceParameters parameters = new HwndSourceParameters("DS4WinMuteRawInputWatcher")
                {
                    Width = 0,
                    Height = 0,
                    PositionX = 0,
                    PositionY = 0,
                    WindowStyle = 0,
                    ParentWindow = new IntPtr(-3) // HWND_MESSAGE
                };

                hwndSource = new HwndSource(parameters);
                hwndSource.AddHook(WndProc);

                RAWINPUTDEVICE[] devices = new RAWINPUTDEVICE[]
                {
                    new RAWINPUTDEVICE
                    {
                        usUsagePage = HID_USAGE_PAGE_GENERIC,
                        usUsage = HID_USAGE_GENERIC_GAMEPAD,
                        dwFlags = RIDEV_INPUTSINK,
                        hwndTarget = hwndSource.Handle
                    },
                    new RAWINPUTDEVICE
                    {
                        usUsagePage = HID_USAGE_PAGE_GENERIC,
                        usUsage = HID_USAGE_GENERIC_JOYSTICK,
                        dwFlags = RIDEV_INPUTSINK,
                        hwndTarget = hwndSource.Handle
                    }
                };

                if (!RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
                {
                    int err = Marshal.GetLastWin32Error();
                    AppLogger.LogToGui($"Mute Raw Input watcher failed to register (Win32 error {err})", true);
                    CleanupHwnd();
                    return;
                }

                isRunning = true;
                AppLogger.LogToGui($"Alt+Tab watcher armed ({triggerButton}) for PID {gamePid}", false);
            }
            catch (Exception ex)
            {
                AppLogger.LogToGui($"Mute Raw Input watcher failed to start: {ex.Message}", true);
                CleanupHwnd();
            }
        }

        /// <summary>
        /// Must be called on the WPF UI thread.
        /// </summary>
        public void Stop()
        {
            if (!isRunning && hwndSource == null)
            {
                return;
            }

            isRunning = false;
            activeStopwatch.Stop();
            dualSenseDeviceCache.Clear();
            onMuteSwitchCompleted = null;

            try
            {
                RAWINPUTDEVICE[] devices = new RAWINPUTDEVICE[]
                {
                    new RAWINPUTDEVICE
                    {
                        usUsagePage = HID_USAGE_PAGE_GENERIC,
                        usUsage = HID_USAGE_GENERIC_GAMEPAD,
                        dwFlags = RIDEV_REMOVE,
                        hwndTarget = IntPtr.Zero
                    },
                    new RAWINPUTDEVICE
                    {
                        usUsagePage = HID_USAGE_PAGE_GENERIC,
                        usUsage = HID_USAGE_GENERIC_JOYSTICK,
                        dwFlags = RIDEV_REMOVE,
                        hwndTarget = IntPtr.Zero
                    }
                };

                RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            }
            catch { }

            CleanupHwnd();
        }

        public void Dispose()
        {
            Stop();
        }

        private void CleanupHwnd()
        {
            if (hwndSource != null)
            {
                try
                {
                    hwndSource.RemoveHook(WndProc);
                    hwndSource.Dispose();
                }
                catch { }
                hwndSource = null;
            }
        }

        private unsafe IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WM_INPUT || !isRunning)
            {
                return IntPtr.Zero;
            }

            uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
            uint dataSize = 0;
            if (GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref dataSize, headerSize) != 0 || dataSize == 0)
            {
                return IntPtr.Zero;
            }

            if (dataSize > rawDataBuffer.Length)
            {
                rawDataBuffer = new byte[dataSize];
            }

            fixed (byte* bufPtr = rawDataBuffer)
            {
                uint copied = GetRawInputData(lParam, RID_INPUT, (IntPtr)bufPtr, ref dataSize, headerSize);
                if (copied == unchecked((uint)-1) || copied < headerSize + 8)
                {
                    return IntPtr.Zero;
                }
            }

            uint dwType = BitConverter.ToUInt32(rawDataBuffer, 0);
            if (dwType != RIM_TYPEHID)
            {
                return IntPtr.Zero;
            }

            IntPtr hDevice = IntPtr.Size == 8
                ? (IntPtr)BitConverter.ToInt64(rawDataBuffer, 8)
                : (IntPtr)BitConverter.ToInt32(rawDataBuffer, 8);

            if (!IsDualSenseDevice(hDevice))
            {
                return IntPtr.Zero;
            }

            int hidOffset = (int)headerSize;
            int dwSizeHid = BitConverter.ToInt32(rawDataBuffer, hidOffset);
            int dwCount = BitConverter.ToInt32(rawDataBuffer, hidOffset + 4);
            int dataOffset = hidOffset + 8;

            if (dwSizeHid <= 0 || dwCount <= 0 || dataOffset + (dwSizeHid * dwCount) > dataSize)
            {
                return IntPtr.Zero;
            }

            for (int r = 0; r < dwCount; r++)
            {
                int reportStart = dataOffset + (r * dwSizeHid);
                byte reportId = rawDataBuffer[reportStart];
                int reportOffset;

                if (reportId == 0x01 && dwSizeHid > 10)
                {
                    // DualSense USB (and DS5 Bridge USB) report 0x01
                    reportOffset = 0;
                }
                else if (reportId == 0x31 && dwSizeHid > 11)
                {
                    // DualSense Bluetooth full report 0x31
                    reportOffset = 1;
                }
                else
                {
                    continue;
                }

                if (!loggedFirstPacket)
                {
                    loggedFirstPacket = true;
                    AppLogger.LogToGui($"Alt+Tab watcher receiving DualSense input (report 0x{reportId:X2}, size {dwSizeHid})", false);
                }

                byte btn9 = rawDataBuffer[reportStart + 9 + reportOffset];
                byte btn10 = rawDataBuffer[reportStart + 10 + reportOffset];
                bool triggerNow = activeTriggerButton switch
                {
                    TurnOffAltTabButton.Mute => (btn10 & 0x04) != 0,
                    TurnOffAltTabButton.PS => (btn10 & 0x01) != 0,
                    TurnOffAltTabButton.TouchpadClick => (btn10 & 0x02) != 0,
                    TurnOffAltTabButton.L3R3 => (btn9 & 0xC0) == 0xC0,
                    _ => false
                };

                if (!triggerNow)
                {
                    seenReleased = true;
                }

                bool risingEdge = triggerNow && !prevMutePressed;
                prevMutePressed = triggerNow;

                if (risingEdge && seenReleased)
                {
                    long elapsed = activeStopwatch.ElapsedMilliseconds;
                    if (elapsed >= ARM_DELAY_MS && (elapsed - lastTriggerElapsedMs) >= TRIGGER_COOLDOWN_MS)
                    {
                        if (Interlocked.CompareExchange(ref switchInFlight, 1, 0) == 0)
                        {
                            lastTriggerElapsedMs = elapsed;
                            uint capturedGamePid = targetGamePid;
                            Action capturedCallback = onMuteSwitchCompleted;
                            Task.Run(() => ExecuteAltTabAndNotify(capturedGamePid, capturedCallback));
                        }
                    }
                }
            }

            return IntPtr.Zero;
        }

        private bool IsDualSenseDevice(IntPtr hDevice)
        {
            if (hDevice == IntPtr.Zero) return false;

            if (dualSenseDeviceCache.TryGetValue(hDevice, out bool cached))
            {
                return cached;
            }

            bool isDualSense = false;
            try
            {
                RID_DEVICE_INFO_HID_FLAT info = new RID_DEVICE_INFO_HID_FLAT
                {
                    cbSize = (uint)Marshal.SizeOf<RID_DEVICE_INFO_HID_FLAT>()
                };
                uint size = info.cbSize;

                uint res = GetRawInputDeviceInfo(hDevice, RIDI_DEVICEINFO, ref info, ref size);
                if (res != unchecked((uint)-1) && info.dwType == RIM_TYPEHID)
                {
                    isDualSense = info.dwVendorId == SONY_VID &&
                                  (info.dwProductId == DUALSENSE_PID || info.dwProductId == DUALSENSE_EDGE_PID);
                }
            }
            catch { }

            if (dualSenseDeviceCache.Count > 32)
            {
                dualSenseDeviceCache.Clear();
            }

            dualSenseDeviceCache[hDevice] = isDualSense;
            return isDualSense;
        }

        private void ExecuteAltTabAndNotify(uint gamePid, Action callback)
        {
            try
            {
                IntPtr fgHwnd = GetForegroundWindow();
                uint fgPid = 0;
                if (fgHwnd != IntPtr.Zero)
                {
                    GetWindowThreadProcessId(fgHwnd, out fgPid);
                }

                uint watchPid = gamePid != 0 ? gamePid : fgPid;

                // 1. Send Alt+Tab via SendInput
                SendAltTab();

                // 2. Wait briefly for foreground window to leave the game
                bool switched = false;
                for (int i = 0; i < 12; i++)
                {
                    Thread.Sleep(25);
                    IntPtr nowHwnd = GetForegroundWindow();
                    if (nowHwnd == IntPtr.Zero)
                    {
                        continue;
                    }

                    GetWindowThreadProcessId(nowHwnd, out uint nowPid);
                    if (watchPid != 0 && nowPid != watchPid)
                    {
                        switched = true;
                        break;
                    }
                    if (watchPid == 0 && nowHwnd != fgHwnd)
                    {
                        switched = true;
                        break;
                    }
                }

                // 3. Fallback: if no other window took focus (or fullscreen game ignored Alt+Tab), minimize the game window
                if (!switched && fgHwnd != IntPtr.Zero)
                {
                    ShowWindow(fgHwnd, SW_MINIMIZE);
                    PostMessage(fgHwnd, WM_SYSCOMMAND, (IntPtr)SC_MINIMIZE, IntPtr.Zero);
                    Thread.Sleep(60);

                    IntPtr afterHwnd = GetForegroundWindow();
                    uint afterPid = 0;
                    if (afterHwnd != IntPtr.Zero)
                    {
                        GetWindowThreadProcessId(afterHwnd, out afterPid);
                    }

                    if (afterHwnd == IntPtr.Zero || (watchPid != 0 && afterPid == watchPid))
                    {
                        IntPtr trayHwnd = FindWindow("Shell_TrayWnd", null);
                        if (trayHwnd != IntPtr.Zero)
                        {
                            SetForegroundWindow(trayHwnd);
                        }
                    }
                }

                AppLogger.LogToGui($"{activeTriggerButton} pressed during AutoProfile pause: switched away from game and resuming DS4Windows", false);
                callback?.Invoke();
            }
            catch (Exception ex)
            {
                AppLogger.LogToGui($"Mute Alt+Tab switch error: {ex.Message}", true);
            }
            finally
            {
                Interlocked.Exchange(ref switchInFlight, 0);
            }
        }

        private static void SendAltTab()
        {
            ushort altScan = (ushort)(MapVirtualKey(VK_LMENU, 0) & 0xFF);
            ushort tabScan = (ushort)(MapVirtualKey(VK_TAB, 0) & 0xFF);

            INPUT[] press = new INPUT[2];
            press[0].Type = INPUT_KEYBOARD;
            press[0].Data.Keyboard.Vk = VK_LMENU;
            press[0].Data.Keyboard.Scan = altScan;
            press[0].Data.Keyboard.Flags = 0;

            press[1].Type = INPUT_KEYBOARD;
            press[1].Data.Keyboard.Vk = VK_TAB;
            press[1].Data.Keyboard.Scan = tabScan;
            press[1].Data.Keyboard.Flags = 0;

            SendInput((uint)press.Length, press, Marshal.SizeOf<INPUT>());
            Thread.Sleep(25);

            INPUT[] release = new INPUT[2];
            release[0].Type = INPUT_KEYBOARD;
            release[0].Data.Keyboard.Vk = VK_TAB;
            release[0].Data.Keyboard.Scan = tabScan;
            release[0].Data.Keyboard.Flags = KEYEVENTF_KEYUP;

            release[1].Type = INPUT_KEYBOARD;
            release[1].Data.Keyboard.Vk = VK_LMENU;
            release[1].Data.Keyboard.Scan = altScan;
            release[1].Data.Keyboard.Flags = KEYEVENTF_KEYUP;

            SendInput((uint)release.Length, release, Marshal.SizeOf<INPUT>());
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct RID_DEVICE_INFO_HID_FLAT
        {
            [FieldOffset(0)] public uint cbSize;
            [FieldOffset(4)] public uint dwType;
            [FieldOffset(8)] public uint dwVendorId;
            [FieldOffset(12)] public uint dwProductId;
            [FieldOffset(16)] public uint dwVersionNumber;
            [FieldOffset(20)] public ushort usUsagePage;
            [FieldOffset(22)] public ushort usUsage;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint Type;
            public MOUSEKEYBDHARDWAREINPUT Data;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct MOUSEKEYBDHARDWAREINPUT
        {
            [FieldOffset(0)] public HARDWAREINPUT Hardware;
            [FieldOffset(0)] public KEYBDINPUT Keyboard;
            [FieldOffset(0)] public MOUSEINPUT Mouse;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint Msg;
            public ushort ParamL;
            public ushort ParamH;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort Vk;
            public ushort Scan;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int X;
            public int Y;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices([In] RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, ref RID_DEVICE_INFO_HID_FLAT pData, ref uint pcbSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    }
}
