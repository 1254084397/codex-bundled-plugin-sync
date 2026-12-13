using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace CodexPluginSync.Core
{
    /// <summary>§10.1 detection only. Closing processes is a GUI-only capability (M3).</summary>
    public static class ProcessGuard
    {
        public static readonly string[] DefaultLockingProcessNames =
            new string[] { "chrome", "msedge", "ChatGPT", "extension-host" };

        public static List<LockingProcess> Detect(List<string> extraNames)
        {
            List<LockingProcess> result = new List<LockingProcess>();
            List<string> names = new List<string>(DefaultLockingProcessNames);
            if (extraNames != null)
            {
                for (int i = 0; i < extraNames.Count; i++)
                {
                    string name = extraNames[i];
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }
                    if (!names.Exists(delegate(string existing) {
                        return string.Equals(existing, name, StringComparison.OrdinalIgnoreCase);
                    }))
                    {
                        names.Add(name);
                    }
                }
            }

            for (int i = 0; i < names.Count; i++)
            {
                string name = names[i];
                Process[] processes;
                try
                {
                    processes = Process.GetProcessesByName(name);
                }
                catch (Exception)
                {
                    continue;
                }
                for (int p = 0; p < processes.Length; p++)
                {
                    using (Process process = processes[p])
                    {
                        LockingProcess entry = new LockingProcess();
                        entry.Name = SafeName(process);
                        try
                        {
                            entry.Pid = process.Id;
                        }
                        catch (Exception)
                        {
                            continue;
                        }
                        try
                        {
                            entry.HasWindow = process.MainWindowHandle != IntPtr.Zero;
                        }
                        catch (Exception)
                        {
                            entry.HasWindow = false;
                        }
                        result.Add(entry);
                    }
                }
            }
            result.Sort(delegate(LockingProcess a, LockingProcess b) { return a.Pid.CompareTo(b.Pid); });
            return result;
        }

        public static void PartitionByWindowPresence(
            List<LockingProcess> locking,
            out List<LockingProcess> headlessOnly,
            out List<LockingProcess> windowedGroups)
        {
            headlessOnly = new List<LockingProcess>();
            windowedGroups = new List<LockingProcess>();
            if (locking == null || locking.Count == 0)
            {
                return;
            }

            HashSet<string> namesWithWindow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < locking.Count; i++)
            {
                if (locking[i] != null && locking[i].HasWindow && !string.IsNullOrEmpty(locking[i].Name))
                {
                    namesWithWindow.Add(locking[i].Name);
                }
            }

            for (int i = 0; i < locking.Count; i++)
            {
                LockingProcess item = locking[i];
                if (item == null) { continue; }
                if (!string.IsNullOrEmpty(item.Name) && namesWithWindow.Contains(item.Name))
                {
                    windowedGroups.Add(item);
                }
                else
                {
                    headlessOnly.Add(item);
                }
            }
        }

        public static List<string> CloseProcesses(List<LockingProcess> targets, int waitMilliseconds = 3000)
        {
            List<string> failures = new List<string>();
            if (targets == null || targets.Count == 0)
            {
                return failures;
            }

            // 先尝试优雅关闭有窗口的主进程，再清理无窗口子进程/后台宿主
            for (int pass = 0; pass < 2; pass++)
            {
                bool wantWindowed = (pass == 0);
                for (int i = 0; i < targets.Count; i++)
                {
                    LockingProcess target = targets[i];
                    if (target == null || target.HasWindow != wantWindowed) { continue; }
                    try
                    {
                        using (Process p = Process.GetProcessById(target.Pid))
                        {
                            if (p.HasExited) { continue; }
                            if (target.HasWindow)
                            {
                                p.CloseMainWindow();
                                if (!p.WaitForExit(waitMilliseconds))
                                {
                                    if (!p.HasExited)
                                    {
                                        p.Kill();
                                        p.WaitForExit(waitMilliseconds);
                                    }
                                }
                            }
                            else
                            {
                                p.Kill();
                                p.WaitForExit(waitMilliseconds);
                            }
                        }
                    }
                    catch (ArgumentException)
                    {
                        // 进程已退出
                    }
                    catch (Exception ex)
                    {
                        failures.Add(target.Name + "(" + target.Pid + "): " + ex.Message);
                    }
                }
            }
            return failures;
        }

        private static string SafeName(Process process)
        {
            try
            {
                return process.ProcessName;
            }
            catch (Exception)
            {
                return "unknown";
            }
        }
    }
}
