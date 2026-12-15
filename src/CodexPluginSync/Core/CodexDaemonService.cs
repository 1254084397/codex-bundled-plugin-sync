using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexPluginSync.Core
{
    public sealed class DaemonSyncOutcome
    {
        public bool Changed;
        public bool Success = true;
        public string Message;
        public DaemonInfo Info = new DaemonInfo();
    }

    /// <summary>
    /// 负责 Codex CLI、app-server 后台守护进程、config.toml (node_repl) 路径修复与 codex doctor 体检。
    /// 全部操作均遵循：无黑框执行、透传 CODEX_HOME、UTF-8 解码、修复前自动备份、无 CLI 时优雅降级。
    /// </summary>
    public static class CodexDaemonService
    {
        [DataContract]
        private sealed class DaemonVersionDto
        {
            [DataMember(Name = "status")]
            public string Status;

            [DataMember(Name = "managedCodexPath")]
            public string ManagedCodexPath;

            [DataMember(Name = "managedCodexVersion")]
            public string ManagedCodexVersion;

            [DataMember(Name = "cliVersion")]
            public string CliVersion;

            [DataMember(Name = "appServerVersion")]
            public string AppServerVersion;
        }

        [DataContract]
        private sealed class DoctorReportDto
        {
            [DataMember(Name = "overallStatus")]
            public string OverallStatus;

            [DataMember(Name = "codexVersion")]
            public string CodexVersion;

            [DataMember(Name = "checks")]
            public Dictionary<string, DoctorCheckDto> Checks;
        }

        [DataContract]
        private sealed class DoctorCheckDto
        {
            [DataMember(Name = "id")]
            public string Id;

            [DataMember(Name = "category")]
            public string Category;

            [DataMember(Name = "status")]
            public string Status;

            [DataMember(Name = "summary")]
            public string Summary;
        }

        [DataContract]
        private sealed class CuaNodeManifestDto
        {
            [DataMember(Name = "platform")]
            public string Platform;

            [DataMember(Name = "arch")]
            public string Arch;

            [DataMember(Name = "node_binary_version")]
            public string NodeBinaryVersion;

            [DataMember(Name = "node_repl_path")]
            public string NodeReplPath;

            [DataMember(Name = "node_modules")]
            public string NodeModules;
        }

        public static string LocateCodexCli()
        {
            string[] candidates = new string[] { "codex.exe", "codex.cmd" };
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] pathDirs = pathEnv.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);

            for (int c = 0; c < candidates.Length; c++)
            {
                for (int i = 0; i < pathDirs.Length; i++)
                {
                    string dir = pathDirs[i].Trim().Trim('"');
                    if (string.IsNullOrEmpty(dir)) { continue; }
                    try
                    {
                        string full = Path.Combine(dir, candidates[c]);
                        if (File.Exists(full)) { return full; }
                    }
                    catch (Exception) { }
                }
            }

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] fallbackPaths = new string[]
            {
                Path.Combine(appData, @"npm\codex.cmd"),
                Path.Combine(localAppData, @"pnpm\codex.cmd"),
                Path.Combine(userProfile, @".cargo\bin\codex.exe")
            };
            for (int i = 0; i < fallbackPaths.Length; i++)
            {
                try
                {
                    if (!string.IsNullOrEmpty(fallbackPaths[i]) && File.Exists(fallbackPaths[i]))
                    {
                        return fallbackPaths[i];
                    }
                }
                catch (Exception) { }
            }

            return null;
        }

        public static DaemonInfo Probe(string codexHome, bool runDoctor)
        {
            DaemonInfo info = new DaemonInfo();
            CodexPaths paths = new CodexPaths(codexHome);

            // 1) 检查 config.toml 中的 node_repl 路径（纯本地只读）
            InspectNodeReplConfig(paths.ConfigTomlPath, DefaultCuaNodeRoot(), info);

            // 2) 探测 codex CLI 与后台守护进程
            string cliPath = LocateCodexCli();
            if (string.IsNullOrEmpty(cliPath))
            {
                info.CliFound = false;
                info.Status = "cli-not-found";
                return info;
            }

            info.CliFound = true;
            info.CliPath = cliPath;

            ProcessRunner.RunResult verResult = RunCodexCommand(cliPath, codexHome, "app-server daemon version", 12000);
            if (verResult.Success && !string.IsNullOrEmpty(verResult.StandardOutput))
            {
                TryApplyDaemonVersionJson(verResult.StandardOutput, info);
            }
            else
            {
                info.Status = IsDaemonNotRunningOutput(verResult) ? "stopped" : "probe-failed";
            }

            if (string.IsNullOrEmpty(info.CliVersion))
            {
                ProcessRunner.RunResult cliVer = RunCodexCommand(cliPath, codexHome, "--version", 8000);
                if (cliVer.Success && !string.IsNullOrEmpty(cliVer.StandardOutput))
                {
                    info.CliVersion = ExtractCliVersion(cliVer.StandardOutput);
                }
            }

            EvaluateDaemonNeeds(info);

            if (runDoctor)
            {
                ProcessRunner.RunResult docResult = RunCodexCommand(cliPath, codexHome, "doctor --json", 25000);
                if (!string.IsNullOrEmpty(docResult.StandardOutput))
                {
                    TryApplyDoctorJson(docResult.StandardOutput, info);
                }
            }

            return info;
        }

        public static DaemonSyncOutcome SyncAndVerify(string codexHome, string backupDirectory, TextWriter output)
        {
            return SyncAndVerifyWithRunner(codexHome, backupDirectory, output, RunCodexCommand, null, null);
        }

        internal static DaemonSyncOutcome SyncAndVerifyWithRunner(
            string codexHome,
            string backupDirectory,
            TextWriter output,
            Func<string, string, string, int, ProcessRunner.RunResult> commandRunner,
            string cliPathOverride,
            string cuaNodeRootOverride)
        {
            DaemonSyncOutcome outcome = new DaemonSyncOutcome();
            CodexPaths paths = new CodexPaths(codexHome);
            DaemonInfo info = outcome.Info;
            Func<string, string, string, int, ProcessRunner.RunResult> runCmd = commandRunner ?? RunCodexCommand;

            // 1) 检查并修复 config.toml 中的 node_repl.exe 失效路径
            InspectNodeReplConfig(paths.ConfigTomlPath, cuaNodeRootOverride ?? DefaultCuaNodeRoot(), info);
            if (info.NeedsConfigRepair && !string.IsNullOrEmpty(info.NodeReplExpectedPath))
            {
                try
                {
                    string backupFile;
                    string repaired = RepairNodeReplConfig(paths.ConfigTomlPath, info.NodeReplExpectedPath, backupDirectory, out backupFile);
                    if (repaired != null)
                    {
                        outcome.Changed = true;
                        info.NodeReplState = "ok";
                        info.NodeReplCurrentPath = info.NodeReplExpectedPath;
                        info.NeedsConfigRepair = false;
                        WriteLineSafe(output, "config.toml：已将 node_repl 路径修复为 " + info.NodeReplExpectedPath +
                            (!string.IsNullOrEmpty(backupFile) ? "（原配置已备份至 " + backupFile + "）" : string.Empty));
                    }
                }
                catch (Exception ex)
                {
                    outcome.Success = false;
                    outcome.Message = "修复 config.toml 失败：" + ex.Message;
                    WriteLineSafe(output, outcome.Message);
                }
            }
            else if (info.NodeReplState == "ok")
            {
                WriteLineSafe(output, "config.toml：node_repl 路径有效，无需修改。");
            }

            // 2) 检查 codex CLI 与 app-server 守护进程
            string cliPath = cliPathOverride ?? LocateCodexCli();
            if (string.IsNullOrEmpty(cliPath))
            {
                info.CliFound = false;
                info.Status = "cli-not-found";
                WriteLineSafe(output, "后台守护进程：未检测到 codex CLI，跳过 app-server 同步与 codex doctor。");
                return outcome;
            }

            info.CliFound = true;
            info.CliPath = cliPath;

            ProcessRunner.RunResult beforeVer = runCmd(cliPath, codexHome, "app-server daemon version", 12000);
            bool probedBefore = beforeVer.Success && !string.IsNullOrEmpty(beforeVer.StandardOutput) &&
                                TryApplyDaemonVersionJson(beforeVer.StandardOutput, info);
            if (!probedBefore)
            {
                info.Status = IsDaemonNotRunningOutput(beforeVer) ? "stopped" : "probe-failed";
                if (string.IsNullOrEmpty(info.CliVersion))
                {
                    ProcessRunner.RunResult cliVer = runCmd(cliPath, codexHome, "--version", 8000);
                    if (cliVer.Success && !string.IsNullOrEmpty(cliVer.StandardOutput))
                    {
                        info.CliVersion = ExtractCliVersion(cliVer.StandardOutput);
                    }
                }
            }
            EvaluateDaemonNeeds(info);

            if (info.NeedsUpdate)
            {
                WriteLineSafe(output, "后台守护进程：检测到版本不一致（CLI=" + (info.CliVersion ?? "?") +
                    "，当前后台=" + (info.AppServerVersion ?? info.ManagedCodexVersion ?? "未知") + "），正在对齐至 CLI 版本…");

                if (string.Equals(info.Status, "running", StringComparison.OrdinalIgnoreCase))
                {
                    WriteLineSafe(output, "后台守护进程：正在停止旧版 app-server 守护进程…");
                    runCmd(cliPath, codexHome, "app-server daemon stop", 15000);
                }

                ProcessRunner.RunResult updateFromCli = runCmd(cliPath, codexHome, "app-server daemon update --from-cli -y", 45000);
                if (!updateFromCli.Success)
                {
                    outcome.Success = false;
                    outcome.Message = "更新 app-server 守护进程失败：" + (updateFromCli.ErrorMessage ?? updateFromCli.StandardError ?? "未知错误");
                    WriteLineSafe(output, outcome.Message);
                }
                else
                {
                    outcome.Changed = true;
                    WriteLineSafe(output, "后台守护进程：已通过 --from-cli 对齐至 " + (info.CliVersion ?? "最新 CLI 版本") + "。");

                    // 解除 --from-cli 的版本固定，恢复后续自动拉取更新能力
                    ProcessRunner.RunResult unlockUpdate = runCmd(cliPath, codexHome, "app-server daemon update", 25000);
                    if (unlockUpdate.Success)
                    {
                        WriteLineSafe(output, "后台守护进程：已解除版本固定（恢复自动更新）。");
                    }
                }
            }

            // 更新后重新探测一次，确认是否需要启动
            ProcessRunner.RunResult midVer = runCmd(cliPath, codexHome, "app-server daemon version", 12000);
            bool probedMid = midVer.Success && !string.IsNullOrEmpty(midVer.StandardOutput) &&
                             TryApplyDaemonVersionJson(midVer.StandardOutput, info);
            if (!probedMid)
            {
                info.Status = IsDaemonNotRunningOutput(midVer) ? "stopped" : "probe-failed";
            }
            EvaluateDaemonNeeds(info);

            if (info.NeedsStart && (probedMid || info.Status == "stopped"))
            {
                WriteLineSafe(output, "后台守护进程：正在启动 app-server 常驻进程…");
                ProcessRunner.RunResult startRes = runCmd(cliPath, codexHome, "app-server daemon start", 20000);
                if (!startRes.Success)
                {
                    outcome.Success = false;
                    outcome.Message = "启动 app-server 守护进程失败：" + (startRes.ErrorMessage ?? startRes.StandardError ?? "未知错误");
                    WriteLineSafe(output, outcome.Message);
                }
                else
                {
                    outcome.Changed = true;
                    ProcessRunner.RunResult afterVer = runCmd(cliPath, codexHome, "app-server daemon version", 12000);
                    bool probedAfter = afterVer.Success && !string.IsNullOrEmpty(afterVer.StandardOutput) &&
                                       TryApplyDaemonVersionJson(afterVer.StandardOutput, info);
                    if (!probedAfter)
                    {
                        info.Status = "probe-failed";
                    }
                    EvaluateDaemonNeeds(info);
                }
            }

            // 终态硬校验：守护进程必须真正处于 running 且版本与 CLI 一致
            if (!string.Equals(info.Status, "running", StringComparison.OrdinalIgnoreCase) || info.NeedsUpdate || info.NeedsStart)
            {
                outcome.Success = false;
                string stateMsg = "后台守护进程终态未就绪（status=" + (info.Status ?? "unknown") +
                    "，cli=" + (info.CliVersion ?? "?") +
                    "，appServer=" + (info.AppServerVersion ?? info.ManagedCodexVersion ?? "?") + "）。";
                if (string.IsNullOrEmpty(outcome.Message))
                {
                    outcome.Message = stateMsg;
                }
                WriteLineSafe(output, stateMsg);
            }
            else
            {
                WriteLineSafe(output, "后台守护进程：已是最新并正在运行（版本=" + (info.AppServerVersion ?? info.CliVersion ?? "?") + "）。");
            }

            // 3) 运行 codex doctor --json 最终体检
            WriteLineSafe(output, "正在运行 codex doctor 进行最终验证…");
            ProcessRunner.RunResult doctorRes = runCmd(cliPath, codexHome, "doctor --json", 25000);
            if (!string.IsNullOrEmpty(doctorRes.StandardOutput))
            {
                TryApplyDoctorJson(doctorRes.StandardOutput, info);
            }

            if (info.DoctorRan)
            {
                WriteLineSafe(output, string.Format(
                    "codex doctor 体检：{0} ok · {1} notes · {2} warn · {3} fail（总状态：{4}）",
                    info.DoctorOk, info.DoctorNotes, info.DoctorWarn, info.DoctorFail, info.DoctorOverallStatus ?? "?"));

                for (int i = 0; i < info.DoctorFailures.Count; i++)
                {
                    WriteLineSafe(output, "  [FAIL] " + info.DoctorFailures[i]);
                }
                for (int i = 0; i < info.DoctorWarnings.Count; i++)
                {
                    WriteLineSafe(output, "  [WARN] " + info.DoctorWarnings[i]);
                }
                if (info.DoctorFail > 0)
                {
                    outcome.Success = false;
                    if (string.IsNullOrEmpty(outcome.Message))
                    {
                        outcome.Message = "codex doctor 检测到 " + info.DoctorFail + " 项失败，请查看日志明细。";
                    }
                }
            }
            else
            {
                outcome.Success = false;
                string docErr = "codex doctor 未能完成体检（" + (doctorRes.ErrorMessage ?? "输出为空或非有效 JSON") + "）。";
                if (string.IsNullOrEmpty(outcome.Message))
                {
                    outcome.Message = docErr;
                }
                WriteLineSafe(output, docErr);
            }

            return outcome;
        }

        public static bool TryApplyDaemonVersionJson(string rawOutput, DaemonInfo info)
        {
            if (string.IsNullOrEmpty(rawOutput) || info == null) { return false; }
            string json = ExtractFirstJsonObject(rawOutput);
            if (json == null) { return false; }
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                using (MemoryStream ms = new MemoryStream(bytes))
                {
                    DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(DaemonVersionDto));
                    DaemonVersionDto dto = (DaemonVersionDto)ser.ReadObject(ms);
                    if (dto == null) { return false; }
                    info.Status = dto.Status;
                    info.ManagedCodexPath = dto.ManagedCodexPath;
                    info.ManagedCodexVersion = dto.ManagedCodexVersion;
                    info.CliVersion = dto.CliVersion;
                    info.AppServerVersion = dto.AppServerVersion;
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool TryApplyDoctorJson(string rawOutput, DaemonInfo info)
        {
            if (string.IsNullOrEmpty(rawOutput) || info == null) { return false; }
            string json = ExtractFirstJsonObject(rawOutput);
            if (json == null) { return false; }
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                using (MemoryStream ms = new MemoryStream(bytes))
                {
                    DataContractJsonSerializerSettings settings = new DataContractJsonSerializerSettings();
                    settings.UseSimpleDictionaryFormat = true;
                    DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(DoctorReportDto), settings);
                    DoctorReportDto dto = (DoctorReportDto)ser.ReadObject(ms);
                    if (dto == null) { return false; }

                    info.DoctorRan = true;
                    info.DoctorOverallStatus = dto.OverallStatus;
                    info.DoctorOk = 0;
                    info.DoctorNotes = 0;
                    info.DoctorWarn = 0;
                    info.DoctorFail = 0;
                    info.DoctorWarnings.Clear();
                    info.DoctorFailures.Clear();

                    if (dto.Checks != null)
                    {
                        foreach (KeyValuePair<string, DoctorCheckDto> kv in dto.Checks)
                        {
                            DoctorCheckDto chk = kv.Value;
                            if (chk == null) { continue; }
                            string st = (chk.Status ?? string.Empty).ToLowerInvariant();
                            string label = (chk.Id ?? kv.Key) + "：" + (chk.Summary ?? st);
                            if (st == "ok")
                            {
                                info.DoctorOk++;
                            }
                            else if (st == "note" || st == "info" || st == "skipped")
                            {
                                info.DoctorNotes++;
                            }
                            else if (st == "warning" || st == "warn" || IsExpectedHeadlessTerminal(chk))
                            {
                                info.DoctorWarn++;
                                if (IsExpectedHeadlessWarning(chk, json))
                                {
                                    info.DoctorWarnings.Add(label + "（桌面端未运行/非交互终端下的正常提示）");
                                }
                                else
                                {
                                    info.DoctorWarnings.Add(label);
                                }
                            }
                            else
                            {
                                info.DoctorFail++;
                                info.DoctorFailures.Add(label);
                            }
                        }
                    }
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsExpectedHeadlessTerminal(DoctorCheckDto chk)
        {
            if (chk == null) { return false; }
            string id = (chk.Id ?? string.Empty).ToLowerInvariant();
            string category = (chk.Category ?? string.Empty).ToLowerInvariant();
            if (!id.Contains("terminal") && category != "terminal")
            {
                return false;
            }
            string summary = (chk.Summary ?? string.Empty).ToLowerInvariant();
            return summary.IndexOf("term=dumb", StringComparison.Ordinal) >= 0 ||
                   summary.IndexOf("colors and cursor control are disabled", StringComparison.Ordinal) >= 0 ||
                   summary.IndexOf("non-interactive", StringComparison.Ordinal) >= 0 ||
                   summary.IndexOf("not a tty", StringComparison.Ordinal) >= 0 ||
                   summary.IndexOf("no tty", StringComparison.Ordinal) >= 0 ||
                   summary.IndexOf("not a terminal", StringComparison.Ordinal) >= 0 ||
                   summary.IndexOf("terminal metadata", StringComparison.Ordinal) >= 0;
        }

        private static bool IsExpectedHeadlessWarning(DoctorCheckDto chk, string rawJson)
        {
            if (IsExpectedHeadlessTerminal(chk))
            {
                return true;
            }
            string id = (chk.Id ?? string.Empty).ToLowerInvariant();
            string category = (chk.Category ?? string.Empty).ToLowerInvariant();
            if ((id.Contains("mcp") || category == "mcp") &&
                rawJson != null && rawJson.IndexOf("BROWSER_USE_ACCESS_", StringComparison.Ordinal) >= 0)
            {
                return true;
            }
            return false;
        }

        public static void InspectNodeReplConfig(string configTomlPath, string cuaNodeRoot, DaemonInfo info)
        {
            if (info == null) { return; }
            info.NodeReplState = "not-configured";
            info.NodeReplCurrentPath = null;
            info.NodeReplExpectedPath = null;
            info.NeedsConfigRepair = false;

            if (string.IsNullOrEmpty(configTomlPath) || !File.Exists(configTomlPath))
            {
                return;
            }

            string content = File.ReadAllText(configTomlPath, Encoding.UTF8);
            string currentExe = ExtractTomlSectionValue(content, "mcp_servers.node_repl", "command");
            if (string.IsNullOrEmpty(currentExe))
            {
                return;
            }

            info.NodeReplCurrentPath = currentExe;
            if (File.Exists(currentExe))
            {
                info.NodeReplState = "ok";
                info.NodeReplExpectedPath = currentExe;
                return;
            }

            info.NodeReplState = "broken";
            string latestExe = FindLatestCuaNodeRepl(cuaNodeRoot);
            if (!string.IsNullOrEmpty(latestExe))
            {
                info.NodeReplExpectedPath = latestExe;
                info.NeedsConfigRepair = true;
            }
        }

        public static string RepairNodeReplConfig(string configTomlPath, string expectedExePath, string backupDirectory)
        {
            string unusedBackupPath;
            return RepairNodeReplConfig(configTomlPath, expectedExePath, backupDirectory, out unusedBackupPath);
        }

        public static string RepairNodeReplConfig(string configTomlPath, string expectedExePath, string backupDirectory, out string backupCreatedPath)
        {
            backupCreatedPath = null;
            if (string.IsNullOrEmpty(configTomlPath) || !File.Exists(configTomlPath) || string.IsNullOrEmpty(expectedExePath))
            {
                return null;
            }

            string original = File.ReadAllText(configTomlPath, Encoding.UTF8);
            string currentExe = ExtractTomlSectionValue(original, "mcp_servers.node_repl", "command");
            if (string.IsNullOrEmpty(currentExe) || string.Equals(currentExe, expectedExePath, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!string.IsNullOrEmpty(backupDirectory))
            {
                Directory.CreateDirectory(backupDirectory);
                string bakPath = Path.Combine(backupDirectory, "config.toml.bak");
                if (File.Exists(bakPath))
                {
                    string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
                    bakPath = Path.Combine(backupDirectory, "config.toml." + stamp + ".bak");
                    int seq = 1;
                    while (File.Exists(bakPath))
                    {
                        bakPath = Path.Combine(backupDirectory, "config.toml." + stamp + "-" + seq.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bak");
                        seq++;
                    }
                }
                File.Copy(configTomlPath, bakPath, false);
                backupCreatedPath = bakPath;
            }

            string updated = ReplaceTomlSectionValue(original, "mcp_servers.node_repl", "command", expectedExePath);

            string expectedBinDir = Path.GetDirectoryName(expectedExePath);
            string expectedModulesDir = string.IsNullOrEmpty(expectedBinDir) ? null : Path.Combine(expectedBinDir, "node_modules");
            if (!string.IsNullOrEmpty(expectedModulesDir) && Directory.Exists(expectedModulesDir))
            {
                string currentModules = ExtractTomlSectionValue(updated, "mcp_servers.node_repl.env", "NODE_REPL_NODE_MODULE_DIRS");
                if (!string.IsNullOrEmpty(currentModules))
                {
                    updated = ReplaceTomlSectionValue(updated, "mcp_servers.node_repl.env", "NODE_REPL_NODE_MODULE_DIRS", expectedModulesDir);
                }
            }

            File.WriteAllText(configTomlPath, updated, new UTF8Encoding(false));
            return expectedExePath;
        }

        private static string DefaultCuaNodeRoot()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, @"OpenAI\Codex\runtimes\cua_node");
        }

        private static string FindLatestCuaNodeRepl(string cuaNodeRoot)
        {
            if (string.IsNullOrEmpty(cuaNodeRoot) || !Directory.Exists(cuaNodeRoot))
            {
                return null;
            }
            string[] dirs = Directory.GetDirectories(cuaNodeRoot);
            string bestExe = null;
            int bestRank = -1; // 2=完整 manifest+modules, 1=仅 exe+modules, 0=仅 exe
            Version bestVersion = new Version(0, 0, 0, 0);
            DateTime bestTime = DateTime.MinValue;

            for (int i = 0; i < dirs.Length; i++)
            {
                string dir = dirs[i];
                string manifestPath = Path.Combine(dir, "manifest.json");
                CuaNodeManifestDto manifest = TryReadCuaNodeManifest(manifestPath);
                if (manifest != null)
                {
                    if (!string.IsNullOrEmpty(manifest.Platform) && !string.Equals(manifest.Platform, "windows", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!string.IsNullOrEmpty(manifest.Arch) && !string.Equals(manifest.Arch, "x64", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                string relExe = (manifest != null && !string.IsNullOrEmpty(manifest.NodeReplPath))
                    ? manifest.NodeReplPath.Replace('/', Path.DirectorySeparatorChar)
                    : @"bin\node_repl.exe";
                string candidateExe = Path.Combine(dir, relExe);
                if (!File.Exists(candidateExe))
                {
                    continue;
                }

                string relModules = (manifest != null && !string.IsNullOrEmpty(manifest.NodeModules))
                    ? manifest.NodeModules.Replace('/', Path.DirectorySeparatorChar)
                    : @"bin\node_modules";
                bool hasModules = Directory.Exists(Path.Combine(dir, relModules));

                int rank = (manifest != null && hasModules) ? 2 : (hasModules ? 1 : 0);
                Version ver = ParseVersionOrZero(manifest != null ? manifest.NodeBinaryVersion : null);
                DateTime wt = File.Exists(manifestPath) ? File.GetLastWriteTimeUtc(manifestPath) : File.GetLastWriteTimeUtc(candidateExe);

                bool isBetter = false;
                if (bestExe == null || rank > bestRank)
                {
                    isBetter = true;
                }
                else if (rank == bestRank)
                {
                    int cmp = ver.CompareTo(bestVersion);
                    if (cmp > 0 || (cmp == 0 && wt > bestTime))
                    {
                        isBetter = true;
                    }
                }

                if (isBetter)
                {
                    bestExe = candidateExe;
                    bestRank = rank;
                    bestVersion = ver;
                    bestTime = wt;
                }
            }
            return bestExe;
        }

        private static CuaNodeManifestDto TryReadCuaNodeManifest(string manifestPath)
        {
            if (string.IsNullOrEmpty(manifestPath) || !File.Exists(manifestPath))
            {
                return null;
            }
            try
            {
                byte[] bytes = File.ReadAllBytes(manifestPath);
                using (MemoryStream ms = new MemoryStream(bytes))
                {
                    DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(CuaNodeManifestDto));
                    return (CuaNodeManifestDto)ser.ReadObject(ms);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static Version ParseVersionOrZero(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return new Version(0, 0, 0, 0);
            }
            Match m = Regex.Match(raw, @"^(\d+\.\d+\.\d+(?:\.\d+)?)");
            if (m.Success)
            {
                Version v;
                if (Version.TryParse(m.Groups[1].Value, out v))
                {
                    return v;
                }
            }
            return new Version(0, 0, 0, 0);
        }

        private static void EvaluateDaemonNeeds(DaemonInfo info)
        {
            if (info == null || !info.CliFound) { return; }
            bool running = string.Equals(info.Status, "running", StringComparison.OrdinalIgnoreCase);
            info.NeedsStart = !running;

            if (!string.IsNullOrEmpty(info.CliVersion))
            {
                bool managedMatch = string.IsNullOrEmpty(info.ManagedCodexVersion) ||
                                    string.Equals(info.ManagedCodexVersion, info.CliVersion, StringComparison.OrdinalIgnoreCase);
                bool appMatch = !running || string.Equals(info.AppServerVersion, info.CliVersion, StringComparison.OrdinalIgnoreCase);
                info.NeedsUpdate = !managedMatch || !appMatch;
            }
        }

        private static bool IsDaemonNotRunningOutput(ProcessRunner.RunResult res)
        {
            if (res == null) { return false; }
            string combined = ((res.StandardError ?? string.Empty) + " " + (res.StandardOutput ?? string.Empty) + " " + (res.ErrorMessage ?? string.Empty));
            return combined.IndexOf("app-server-control.sock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   combined.IndexOf("failed to connect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   combined.IndexOf("os error 10061", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static ProcessRunner.RunResult RunCodexCommand(string cliPath, string codexHome, string arguments, int timeoutMs)
        {
            Dictionary<string, string> env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(codexHome))
            {
                env["CODEX_HOME"] = codexHome;
            }
            env["NO_COLOR"] = "1";
            env["TERM"] = "xterm-256color";

            Encoding utf8NoBom = new UTF8Encoding(false);
            if (cliPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                cliPath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                string wrappedArgs = "/d /s /c \"\"" + cliPath + "\" " + arguments + "\"";
                return ProcessRunner.Run(cmdExe, wrappedArgs, timeoutMs, null, null, env, utf8NoBom);
            }
            return ProcessRunner.Run(cliPath, arguments, timeoutMs, null, null, env, utf8NoBom);
        }

        private static string ExtractCliVersion(string text)
        {
            Match m = Regex.Match(text ?? string.Empty, @"\b(\d+\.\d+\.\d+(?:[-+][A-Za-z0-9.]+)?)\b");
            return m.Success ? m.Groups[1].Value : null;
        }

        private static string ExtractFirstJsonObject(string text)
        {
            if (string.IsNullOrEmpty(text)) { return null; }
            int start = text.IndexOf('{');
            int end = text.LastIndexOf('}');
            if (start < 0 || end <= start) { return null; }
            return text.Substring(start, end - start + 1);
        }

        private static string ExtractTomlSectionValue(string content, string sectionName, string key)
        {
            string[] lines = content.Replace("\r\n", "\n").Split('\n');
            bool inSection = false;
            string expectedHeader = "[" + sectionName + "]";
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith("[", StringComparison.Ordinal))
                {
                    inSection = string.Equals(trimmed, expectedHeader, StringComparison.Ordinal);
                    continue;
                }
                if (!inSection || trimmed.StartsWith("#", StringComparison.Ordinal) || trimmed.Length == 0)
                {
                    continue;
                }
                Match m = Regex.Match(trimmed, "^" + Regex.Escape(key) + "\\s*=\\s*(['\"])(.*?)\\1");
                if (m.Success)
                {
                    string val = m.Groups[2].Value;
                    if (m.Groups[1].Value == "\"")
                    {
                        val = val.Replace("\\\\", "\\");
                    }
                    return val;
                }
            }
            return null;
        }

        private static string ReplaceTomlSectionValue(string content, string sectionName, string key, string newValue)
        {
            string lineBreak = content.Contains("\r\n") ? "\r\n" : "\n";
            string[] lines = content.Replace("\r\n", "\n").Split('\n');
            bool inSection = false;
            string expectedHeader = "[" + sectionName + "]";
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith("[", StringComparison.Ordinal))
                {
                    inSection = string.Equals(trimmed, expectedHeader, StringComparison.Ordinal);
                    continue;
                }
                if (!inSection || trimmed.StartsWith("#", StringComparison.Ordinal) || trimmed.Length == 0)
                {
                    continue;
                }
                Match m = Regex.Match(lines[i], "^(\\s*" + Regex.Escape(key) + "\\s*=\\s*)(['\"])(.*?)(\\2)(.*)$");
                if (m.Success)
                {
                    string quote = m.Groups[2].Value;
                    string encoded = quote == "\"" ? newValue.Replace("\\", "\\\\") : newValue;
                    lines[i] = m.Groups[1].Value + quote + encoded + quote + m.Groups[5].Value;
                    break;
                }
            }
            return string.Join(lineBreak, lines);
        }

        private static void WriteLineSafe(TextWriter writer, string line)
        {
            if (writer != null && line != null)
            {
                writer.WriteLine(line);
            }
        }
    }
}
