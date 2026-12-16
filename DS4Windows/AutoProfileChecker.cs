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
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Diagnostics; // StopWatch
using System.Threading; // Sleep
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using DS4Windows;

namespace DS4WinWPF
{
    [SuppressUnmanagedCodeSecurity]
    public class AutoProfileChecker
    {
        private AutoProfileHolder profileHolder;
        private IntPtr prevForegroundWnd = IntPtr.Zero;
        private uint prevForegroundProcessID;
        private string prevForegroundProcessName = string.Empty;
        private string prevForegroundWndTitleName = string.Empty;
        private StringBuilder autoProfileCheckTextBuilder = new StringBuilder(1000);
        private int autoProfileDebugLogLevel = 0;
        private bool turnOffTemp;
        private AutoProfileEntity tempAutoProfile;
        private bool running;
        private readonly object processLock = new object();

        public int AutoProfileDebugLogLevel { get => autoProfileDebugLogLevel; set => autoProfileDebugLogLevel = value; }
        public bool Running { get => running; set => running = value; }
        public uint LastTurnOffProcessId { get; private set; }
        public TurnOffAltTabButton LastTurnOffAltTabButton { get; private set; } = TurnOffAltTabButton.Mute;

        public delegate void ChangeServiceHandler(AutoProfileChecker sender, bool state);
        public event ChangeServiceHandler RequestServiceChange;

        public AutoProfileChecker(AutoProfileHolder holder)
        {
            profileHolder = holder;
        }

        public void Process()
        {
            lock (processLock)
            {
                ProcessInternal();
            }
        }

        public void ForceResumeIfTurnedOff()
        {
            lock (processLock)
            {
                if (!turnOffTemp) return;

                // Re-check current foreground window first; if focus actually left the TurnOff app (or went to desktop/none), resume DS4Windows immediately
                prevForegroundWnd = IntPtr.Zero;
                ProcessInternal();

                if (turnOffTemp && !App.rootHub.running)
                {
                    IntPtr fg = GetForegroundWindow();
                    uint fgPid = 0;
                    if (fg != IntPtr.Zero)
                    {
                        GetWindowThreadProcessId(fg, out fgPid);
                    }

                    if (fg == IntPtr.Zero || (LastTurnOffProcessId != 0 && fgPid != LastTurnOffProcessId))
                    {
                        turnOffTemp = false;
                        LastTurnOffProcessId = 0;
                        tempAutoProfile = null;
                        SetAndWaitServiceStatus(true);
                    }
                }
            }
        }

        private void ProcessInternal()
        {
            string topProcessName, topWindowTitle;
            bool turnOffDS4WinApp = false;
            AutoProfileEntity matchedProfileEntity = null;

            if (GetTopWindowName(out topProcessName, out topWindowTitle))
            {
                // Find a profile match based on autoprofile program path and wnd title list.
                // The same program may set different profiles for each of the controllers, so we need an array of newProfileName[controllerIdx] values.
                for (int i = 0, pathsLen = profileHolder.AutoProfileColl.Count; i < pathsLen; i++)
                {
                    AutoProfileEntity tempEntity = profileHolder.AutoProfileColl[i];
                    if (tempEntity.IsMatch(topProcessName, topWindowTitle))
                    {
                        if (autoProfileDebugLogLevel > 0)
                            DS4Windows.AppLogger.LogToGui($"DEBUG: Auto-Profile. Rule#{i + 1}  Path={tempEntity.path}  Title={tempEntity.title}", false, true);

                        // Matching autoprofile rule found
                        turnOffDS4WinApp = tempEntity.Turnoff;
                        matchedProfileEntity = tempEntity;
                        break;
                    }
                }

                if (matchedProfileEntity != null)
                {
                    bool forceLoadProfile = false;

                    if (!turnOffDS4WinApp && turnOffTemp)
                    {
                        // DS4Win was temporarily turned off by another auto-profile rule. Turn DS4Win on before trying to load a new profile because otherwise the new profile won't do anything.
                        // Force load the profile when DS4Win service afer waking up DS4Win service to make sure that the new profile will be active.
                        turnOffTemp = false;
                        LastTurnOffProcessId = 0;
                        SetAndWaitServiceStatus(true);
                        forceLoadProfile = true;
                    }

                    // Program match found. Check if the new profile is different than current profile of the controller. Load the new profile only if it is not already loaded.
                    for (int j = 0; j < ControlService.CURRENT_DS4_CONTROLLER_LIMIT; j++)
                    {
                        string tempname = matchedProfileEntity.ProfileNames[j];
                        if (tempname != string.Empty && tempname != "(none)")
                        {
                            if ((Global.useTempProfile[j] && tempname != Global.tempprofilename[j]) ||
                                (!Global.useTempProfile[j] && tempname != Global.ProfilePath[j]) ||
                                forceLoadProfile)
                            {
                                if (autoProfileDebugLogLevel > 0)
                                    DS4Windows.AppLogger.LogToGui($"DEBUG: Auto-Profile. LoadProfile Controller {j + 1}={tempname}", false, true);

                                if (Global.autoProfileSwitchNotifyChoice !=
                                    AutoProfileDisplayProfileSwitchChoices.None)
                                {
                                    DisplayProfileChange(j, tempname);
                                }

                                DS4Device device = Program.rootHub.DS4Controllers[j];
                                if (device != null)
                                {
                                    // Wait for controller to be in a wait period
                                    int tempInd = j;
                                    device.HaltReportingRunAction(() =>
                                    {
                                        Global.LoadTempProfile(tempInd, tempname, true, Program.rootHub); // j is controller index, i is filename
                                                                                                            // if (LaunchProgram[j] != string.Empty) Process.Start(LaunchProgram[j]);
                                    });
                                }
                                else
                                {
                                    Global.LoadTempProfile(j, tempname, true, Program.rootHub); // j is controller index, i is filename
                                                                                                    // if (LaunchProgram[j] != string.Empty) Process.Start(LaunchProgram[j]);
                                }
                            }
                            else
                            {
                                if (autoProfileDebugLogLevel > 0)
                                    DS4Windows.AppLogger.LogToGui($"DEBUG: Auto-Profile. LoadProfile Controller {j + 1}={tempname} (already loaded)", false, true);
                            }
                        }
                    }

                    if (turnOffDS4WinApp)
                    {
                        turnOffTemp = true;
                        LastTurnOffProcessId = prevForegroundProcessID;
                        LastTurnOffAltTabButton = matchedProfileEntity.TurnOffAltTabButton;
                        if (App.rootHub.running)
                        {
                            if (autoProfileDebugLogLevel > 0)
                                DS4Windows.AppLogger.LogToGui($"DEBUG: Auto-Profile. Turning DS4Windows temporarily off", false, true);

                            SetAndWaitServiceStatus(false);
                        }
                        else
                        {
                            // Ensure MainWindow still arms the passive Alt+Tab watcher even if
                            // DS4Windows was already stopped or transitioning when focus entered the game.
                            RequestServiceChange?.Invoke(this, false);
                        }
                    }

                    tempAutoProfile = matchedProfileEntity;
                }
                else if (tempAutoProfile != null)
                {
                    if (turnOffTemp)
                    {
                        turnOffTemp = false;
                        LastTurnOffProcessId = 0;
                        if (!App.rootHub.running)
                        {
                            if (autoProfileDebugLogLevel > 0)
                                DS4Windows.AppLogger.LogToGui($"DEBUG: Auto-Profile. Turning DS4Windows on after leaving TurnOff app", false, true);

                            SetAndWaitServiceStatus(true);
                        }
                    }

                    tempAutoProfile = null;
                    for (int j = 0; j < ControlService.CURRENT_DS4_CONTROLLER_LIMIT; j++)
                    {
                        if (Global.useTempProfile[j])
                        {
                            if (DS4Windows.Global.AutoProfileRevertDefaultProfile)
                            {
                                if (autoProfileDebugLogLevel > 0)
                                    DS4Windows.AppLogger.LogToGui($"DEBUG: Auto-Profile. Unknown process. Reverting to default profile. Controller {j + 1}={Global.ProfilePath[j]} (default)", false, true);

                                if (Global.autoProfileSwitchNotifyChoice !=
                                    AutoProfileDisplayProfileSwitchChoices.None)
                                {
                                    DisplayProfileChange(j, "default");
                                }

                                DS4Device device = Program.rootHub.DS4Controllers[j];
                                if (device != null)
                                {
                                    // Wait for controller to be in a wait period
                                    int tempInd = j;
                                    device.HaltReportingRunAction(() =>
                                    {
                                        Global.LoadProfile(tempInd, false, Program.rootHub);
                                    });
                                }
                                else
                                {
                                    Global.LoadProfile(j, false, Program.rootHub);
                                }
                            }
                            else
                            {
                                if (autoProfileDebugLogLevel > 0)
                                    DS4Windows.AppLogger.LogToGui($"DEBUG: Auto-Profile. Unknown process. Existing profile left as active. Controller {j + 1}={Global.tempprofilename[j]}", false, true);
                            }
                        }
                    }
                }
            }
        }

        private bool GetTopWindowName(out string topProcessName, out string topWndTitleName)
        {
            IntPtr hWnd = GetForegroundWindow();
            if (hWnd == IntPtr.Zero)
            {
                // Foreground lost (e.g., closed/minimized game to empty desktop).
                // If an AutoProfile is currently active, signal a change so DS4Windows resumes / reverts cleanly.
                prevForegroundWnd = IntPtr.Zero;
                prevForegroundProcessID = 0;
                prevForegroundProcessName = string.Empty;
                prevForegroundWndTitleName = string.Empty;
                topProcessName = topWndTitleName = String.Empty;
                return tempAutoProfile != null;
            }

            bool hasValidCachedPath = !string.IsNullOrEmpty(prevForegroundProcessName) &&
                !prevForegroundProcessName.EndsWith("\\applicationframehost.exe", StringComparison.OrdinalIgnoreCase);

            if (hWnd == prevForegroundWnd && hasValidCachedPath)
            {
                // checking if current window title has changed, otherwise return cached values
                topProcessName = prevForegroundProcessName;
                var title = GetWindowTitle((HWND)hWnd).ToLower();
                if (title != prevForegroundWndTitleName)
                {
                    prevForegroundWndTitleName = topWndTitleName = title;
                    return true;
                }
                topWndTitleName = prevForegroundWndTitleName;
                return false;
            }

            prevForegroundWnd = hWnd;

            uint lpdwProcessId = 0;
            GetWindowThreadProcessId(hWnd, out lpdwProcessId);

            if (lpdwProcessId != 0 && lpdwProcessId == prevForegroundProcessID && hasValidCachedPath)
            {
                topProcessName = prevForegroundProcessName;
            }
            else
            {
                prevForegroundProcessID = lpdwProcessId;
                string resolvedPath = QueryProcessImagePath(lpdwProcessId);

                // UWP / Microsoft Store / Xbox Game Pass apps can be hosted inside ApplicationFrameHost.exe;
                // resolve the real child window PID so path-based AutoProfiles match the actual game executable.
                if (resolvedPath.EndsWith("\\applicationframehost.exe", StringComparison.OrdinalIgnoreCase))
                {
                    uint childPid = FindHostedUwpProcessId(hWnd, lpdwProcessId);
                    if (childPid != 0)
                    {
                        string childPath = QueryProcessImagePath(childPid);
                        if (!string.IsNullOrEmpty(childPath))
                        {
                            prevForegroundProcessID = childPid;
                            resolvedPath = childPath;
                        }
                    }
                }

                prevForegroundProcessName = topProcessName = resolvedPath;
            }

            autoProfileCheckTextBuilder.Clear();
            GetWindowText(hWnd, autoProfileCheckTextBuilder, autoProfileCheckTextBuilder.Capacity);
            prevForegroundWndTitleName = topWndTitleName = autoProfileCheckTextBuilder.ToString().ToLower();

            if (autoProfileDebugLogLevel > 0)
                DS4Windows.AppLogger.LogToGui($"DEBUG: Auto-Profile. PID={prevForegroundProcessID}  Path={topProcessName} | WND={hWnd}  Title={topWndTitleName}", false, true);

            return true;
        }

        private string QueryProcessImagePath(uint processId)
        {
            if (processId == 0)
                return string.Empty;

            // Use PROCESS_QUERY_LIMITED_INFORMATION (0x1000) + QueryFullProcessImageName so protected,
            // anti-cheat, elevated, and Xbox Game Pass / WindowsApps processes are resolved without PROCESS_VM_READ.
            IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (hProcess == IntPtr.Zero)
                return string.Empty;

            try
            {
                autoProfileCheckTextBuilder.Clear();
                int capacity = autoProfileCheckTextBuilder.Capacity;
                if (QueryFullProcessImageName(hProcess, 0, autoProfileCheckTextBuilder, ref capacity) && capacity > 0)
                {
                    return autoProfileCheckTextBuilder.Replace('/', '\\').ToString().ToLower();
                }

                return string.Empty;
            }
            finally
            {
                CloseHandle(hProcess);
            }
        }

        private static uint FindHostedUwpProcessId(IntPtr hostHwnd, uint hostPid)
        {
            uint foundPid = 0;
            EnumChildWindows(hostHwnd, (childHwnd, _) =>
            {
                GetWindowThreadProcessId(childHwnd, out uint childPid);
                if (childPid != 0 && childPid != hostPid)
                {
                    foundPid = childPid;
                    return false; // stop enumerating
                }
                return true;
            }, IntPtr.Zero);
            return foundPid;
        }

        private static unsafe string GetWindowTitle(HWND handle)
        {
            var strLength = PInvoke.GetWindowTextLength(handle) + 1;
            if (strLength <= 1)
                return string.Empty;
            if (strLength > 2048)
                strLength = 2048;

            var buffer = stackalloc char[strLength];
            if (PInvoke.GetWindowText(handle, buffer, strLength) > 0)
                return Marshal.PtrToStringAuto((IntPtr)buffer) ?? string.Empty;
            return string.Empty;
        }

        private void SetAndWaitServiceStatus(bool serviceRunningStatus)
        {
            // Start or Stop the service only if it is not already in the requested state
            if (App.rootHub.running != serviceRunningStatus)
            {
                RequestServiceChange?.Invoke(this, serviceRunningStatus);

                // Wait until DS4Win app service is running or stopped (as requested by serviceRunningStatus value) or timeout.
                // LoadProfile call fails if a new profile is loaded while DS4Win service is still in stopped state (ie the loaded temp profile doesn't do anything).
                Stopwatch sw = new Stopwatch();
                sw.Start();
                while (App.rootHub.running != serviceRunningStatus && sw.Elapsed.TotalSeconds < 10)
                {
                    Thread.Sleep(25);
                }
            }
        }

        private void DisplayProfileChange(int ind, string profile)
        {
            switch (Global.autoProfileSwitchNotifyChoice)
            {
                case AutoProfileDisplayProfileSwitchChoices.Log:
                    {
                        string prolog = string.Format(DS4WinWPF.Properties.Resources.UsingAutoTempProfile, (ind + 1).ToString(), profile);
                        DS4Windows.AppLogger.LogToGui(prolog, false);
                    }

                    break;
                case AutoProfileDisplayProfileSwitchChoices.Notification:
                    {
                        string prolog = string.Format(DS4WinWPF.Properties.Resources.UsingAutoTempProfile, (ind + 1).ToString(), profile);
                        DS4Windows.AppLogger.LogToTray(prolog);
                    }

                    break;
                case AutoProfileDisplayProfileSwitchChoices.LogAndNotification:
                    {
                        string prolog = string.Format(DS4WinWPF.Properties.Resources.UsingAutoTempProfile, (ind + 1).ToString(), profile);
                        DS4Windows.AppLogger.LogToGui(prolog, false);
                        DS4Windows.AppLogger.LogToTray(prolog);
                    }

                    break;
                default:
                    break;
            }
        }

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nSize);

        private const int WINEVENT_OUTOFCONTEXT = 0x0000;
        private const int EVENT_OBJECT_NAMECHANGE = 0x800C;
    }
}
