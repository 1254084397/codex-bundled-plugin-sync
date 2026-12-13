using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace CodexPluginSync.Core
{
    public sealed class SyncOptions
    {
        public string CodexHome;
        public string SourceBundleOverride;
        public bool Force;
        /// <summary>selftest 专用：跳过 Chrome native host（不读注册表、不改真实清单）。</summary>
        public bool SkipNativeHost;
        /// <summary>selftest 专用：跳过 EFS 预检/开启/恢复（不调用 cipher）。</summary>
        public bool SkipEfs;
        /// <summary>selftest 专用：跳过进程守卫（不读真实进程列表）。</summary>
        public bool SkipProcessCheck;
        /// <summary>需要写插件目录时，是否自动关闭纯无窗口后台占用进程（如 extension-host）；CLI 默认 false，GUI 显式启用。</summary>
        public bool AutoCloseHeadlessLocking = false;
        /// <summary>CLI 显式参数：自动关闭包括有窗口程序在内的所有锁定进程。</summary>
        public bool CloseLocking;
        /// <summary>GUI 确认回调：当存在有窗口占用进程时询问用户是否关闭后继续。</summary>
        public Func<List<LockingProcess>, bool> ConfirmCloseWindowedLocking;
        public TextWriter Out;
        public TextWriter Err;
        public volatile bool CancelRequested;
        public Action<string, string> OnPhaseChanged;
    }

    public sealed class SyncRunResult
    {
        public int ExitCode = ExitCodesLocator.Error;
        public string Status;
        public string Message;
        public List<string> Lines = new List<string>();
    }

    /// <summary>避免 Core 依赖 Cli：这里只声明本类用到的退出码。</summary>
    public static class ExitCodesLocator
    {
        public const int Ok = 0;
        public const int Error = 1;
        public const int NeedsAttention = 2;
    }

    /// <summary>
    /// `--sync` 的 C# 实现（M1 增量 3）。
    /// 组件集合 → stage（保留 junction）→ §8 EFS 预检 → 七阶段事务 → §9.4 native host 钩子。
    /// </summary>
    public static class SyncEngine
    {
        private static readonly string[] ManagedPlugins = new string[] { "browser", "chrome", "computer-use" };

        public static SyncRunResult Run(SyncOptions options)
        {
            SyncRunResult result = new SyncRunResult();
            TextWriter output = options.Out ?? Console.Out;
            TextWriter error = options.Err ?? Console.Error;

            try
            {
                Settings settings = Settings.Load(null);
                string codexHome = CodexPaths.ResolveCodexHome(options.CodexHome ?? settings.CodexHome);
                CodexPaths paths = new CodexPaths(codexHome);

                // §6.6：上次没写完的操作先按矩阵收尾；收不干净就停在这里。---------------
                RecoveryOutcome recovery = RecoveryRunner.Run(paths, output);
                if (recovery.NeedsAttention)
                {
                    result.Status = SyncTransaction.StatusNeedsAttention;
                    result.ExitCode = ExitCodesLocator.NeedsAttention;
                    result.Message = "上次操作遗留状态无法自动判定，本次未写入任何内容：" + recovery.Message;
                    output.WriteLine(result.Message);
                    for (int i = 0; i < recovery.Rows.Count; i++) { output.WriteLine("  " + recovery.Rows[i]); }
                    return result;
                }
                if (recovery.Actions.Count > 0)
                {
                    result.Lines.Add("恢复：" + recovery.Message);
                    for (int i = 0; i < recovery.Actions.Count; i++)
                    {
                        result.Lines.Add("恢复：" + recovery.Actions[i]);
                    }
                }

                string sourceBundle = options.SourceBundleOverride;
                string appxVersion = "override";                if (string.IsNullOrEmpty(sourceBundle))
                {
                    DesktopPackage package = AppxLocator.Locate();
                    if (!package.Found)
                    {
                        result.Message = "找不到 Codex Desktop 的内置插件目录：" + package.Error;
                        error.WriteLine(result.Message);
                        return result;
                    }
                    sourceBundle = package.SourceBundle;
                    appxVersion = package.Version;
                }

                string chromeVersion = null;
                NativeHostResult nativeHost = null;
                List<SyncTarget> targets = new List<SyncTarget>();
                string runId = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" +
                    Guid.NewGuid().ToString("N").Substring(0, 6);
                string backupDirectory = Path.Combine(paths.BackupsRoot, "openai-bundled-sync-" + runId);

                Func<bool> isCancelled = () => options.CancelRequested;
                try
                {
                    // 1) Marketplace -------------------------------------------------
                    bool bundleNeedsSync = options.Force || !MarketplaceIsCurrent(sourceBundle, paths.MarketBundle);
                    if (bundleNeedsSync)
                    {
                        SyncTarget marketplace = new SyncTarget();
                        marketplace.Component = "marketplace";
                        marketplace.LivePath = paths.MarketBundle;
                        marketplace.StagePath = Path.Combine(paths.MarketParent, "openai-bundled.stage-" + runId);
                        marketplace.BackupPath = Path.Combine(backupDirectory, "marketplace.previous");
                        marketplace.ExistedBefore = Directory.Exists(paths.MarketBundle);
                        Directory.CreateDirectory(paths.MarketParent);
                        targets.Add(marketplace);
                        Installer.CopyTreePreservingLinks(sourceBundle, marketplace.StagePath, isCancelled);
                        result.Lines.Add("staged marketplace（" + CountFiles(marketplace.StagePath) + " 个文件）");
                    }

                    // 2) 受管缓存 -----------------------------------------------------
                    for (int i = 0; i < ManagedPlugins.Length; i++)
                    {
                        if (options.CancelRequested)
                        {
                            throw new OperationCanceledException("用户已取消同步。");
                        }

                        string plugin = ManagedPlugins[i];
                        string sourcePlugin = Path.Combine(Path.Combine(sourceBundle, "plugins"), plugin);
                        if (!Directory.Exists(sourcePlugin))
                        {
                            result.Message = "内置包中缺少插件：" + plugin;
                            error.WriteLine(result.Message);
                            return result;
                        }
                        string manifestPath = Path.Combine(sourcePlugin, ".codex-plugin\\plugin.json");
                        PluginManifestDto manifest = PluginInventory.TryReadManifest(manifestPath);
                        if (manifest == null || string.IsNullOrEmpty(manifest.Version))
                        {
                            result.Message = "内置插件清单不可读：" + manifestPath;
                            error.WriteLine(result.Message);
                            return result;
                        }
                        string version = manifest.Version;
                        if (plugin == "chrome") { chromeVersion = version; }
                        string livePath = Path.Combine(paths.CacheParent, plugin);
                        string cachedManifest = Path.Combine(Path.Combine(livePath, version), ".codex-plugin\\plugin.json");
                        if (!options.Force && File.Exists(cachedManifest))
                        {
                            result.Lines.Add(plugin + "：已是 " + version + "，跳过");
                            continue;
                        }

                        SyncTarget target = new SyncTarget();
                        target.Component = "cache:" + plugin;
                        target.LivePath = livePath;
                        target.StagePath = Path.Combine(paths.CacheParent, plugin + ".stage-" + runId);
                        target.BackupPath = Path.Combine(backupDirectory, "cache-" + plugin + ".previous");
                        target.ExistedBefore = Directory.Exists(livePath);

                        string versionStage = Path.Combine(target.StagePath, version);
                        Directory.CreateDirectory(target.StagePath);
                        targets.Add(target);
                        Installer.CopyTreePreservingLinks(sourcePlugin, versionStage, isCancelled);
                        result.Lines.Add("staged " + plugin + "@" + version + "（" + CountFiles(versionStage) + " 个文件）");
                    }
                }
                catch (OperationCanceledException)
                {
                    for (int j = 0; j < targets.Count; j++)
                    {
                        try { if (Directory.Exists(targets[j].StagePath)) Directory.Delete(targets[j].StagePath, true); } catch (Exception) { }
                    }
                    result.Status = SyncTransaction.StatusAborted;
                    result.Message = "用户已取消同步。";
                    result.ExitCode = ExitCodesLocator.Ok;
                    output.WriteLine(result.Message);
                    return result;
                }
                catch (Exception ex)
                {
                    for (int j = 0; j < targets.Count; j++)
                    {
                        try { if (Directory.Exists(targets[j].StagePath)) Directory.Delete(targets[j].StagePath, true); } catch (Exception) { }
                    }
                    result.Status = "error";
                    result.Message = "准备暂存区失败：" + ex.Message;
                    result.ExitCode = ExitCodesLocator.Error;
                    error.WriteLine(result.Message);
                    return result;
                }

                if (targets.Count == 0)
                {
                    if (!string.IsNullOrEmpty(options.SourceBundleOverride))
                    {
                        result.Status = "no-op";
                        result.Message = "全部组件已是最新，无需写入。";
                        result.ExitCode = ExitCodesLocator.Ok;
                        output.WriteLine(result.Message);
                        return result;
                    }

                    output.WriteLine("插件与缓存已是最新，继续检查后台守护进程、config.toml 与 codex doctor…");
                    DaemonSyncOutcome daemonOnly = CodexDaemonService.SyncAndVerify(codexHome, backupDirectory, output);
                    if (!daemonOnly.Success)
                    {
                        result.Status = "error";
                        result.Message = daemonOnly.Message ?? "后台守护进程同步或体检未通过。";
                        result.ExitCode = ExitCodesLocator.Error;
                    }
                    else if (daemonOnly.Changed)
                    {
                        result.Status = SyncTransaction.StatusCommitted;
                        result.Message = "内置插件已是最新，已完成后台守护进程/配置同步与体检。";
                        result.ExitCode = ExitCodesLocator.Ok;
                    }
                    else
                    {
                        result.Status = "no-op";
                        result.Message = "全部组件与后台守护进程均已是最新，无需写入。";
                        result.ExitCode = ExitCodesLocator.Ok;
                    }
                    output.WriteLine(result.Message);
                    return result;
                }

                // §10.1：仅当确实需要写入插件/市场目录（targets.Count > 0）时检查进程守卫；
                // 若仅需更新/启动后台守护进程或修复 config.toml，忽略 extension-host 等插件锁进程直接放行。
                if (!options.SkipProcessCheck)
                {
                    List<LockingProcess> locking = ProcessGuard.Detect(settings.ExtraLockingProcesses);
                    if (locking.Count > 0)
                    {
                        List<LockingProcess> headlessOnly;
                        List<LockingProcess> windowedGroups;
                        ProcessGuard.PartitionByWindowPresence(locking, out headlessOnly, out windowedGroups);

                        if (windowedGroups.Count == 0)
                        {
                            // 仅存在纯无窗口后台占用进程（如 extension-host）
                            if (options.AutoCloseHeadlessLocking || options.CloseLocking)
                            {
                                output.WriteLine("检测到纯后台占用进程，正在自动关闭：" + DescribeLocking(headlessOnly));
                                ProcessGuard.CloseProcesses(headlessOnly);
                                locking = ProcessGuard.Detect(settings.ExtraLockingProcesses);
                            }
                        }
                        else
                        {
                            // 存在有窗口程序时，必须先取得确认再关闭任何进程，避免用户拒绝后后台进程已被终止
                            bool shouldClose = options.CloseLocking ||
                                (options.ConfirmCloseWindowedLocking != null && options.ConfirmCloseWindowedLocking(locking));
                            if (shouldClose)
                            {
                                output.WriteLine("正在关闭占用进程以继续同步：" + DescribeLocking(locking));
                                ProcessGuard.CloseProcesses(locking);
                                locking = ProcessGuard.Detect(settings.ExtraLockingProcesses);
                            }
                        }
                    }

                    if (locking.Count > 0)
                    {
                        for (int j = 0; j < targets.Count; j++)
                        {
                            try { if (Directory.Exists(targets[j].StagePath)) Directory.Delete(targets[j].StagePath, true); } catch (Exception) { }
                        }
                        result.Status = SyncTransaction.StatusAborted;
                        result.ExitCode = ExitCodesLocator.Error;
                        result.Message = "检测到会锁住插件目录的进程，未写入任何内容（请先完全退出）：" + DescribeLocking(locking);
                        error.WriteLine(result.Message);
                        return result;
                    }
                }

                Directory.CreateDirectory(paths.BackupsRoot);

                // §8 EFS：stage 前记录/开启，收尾只撤销本次自己的开启；未恢复不静默。
                EfsState efsState = null;
                SyncTransactionResult transaction = null;
                try
                {
                    if (!options.SkipEfs)
                    {
                        try
                        {
                            efsState = Efs.PrepareForWrite(paths.MarketParent);
                            result.Lines.Add("EFS：preEncrypted=" + efsState.PreEncrypted + "，enabledByThisRun=" + efsState.EnabledByThisRun);
                        }
                        catch (Exception efsError)
                        {
                            // 别人的机器可能根本不支持 EFS（FAT32/exFAT、组策略禁用等）。
                            // 那是环境限制，不是同步失败：说清楚然后继续，不静默。
                            if (Efs.SupportsEfs(paths.MarketParent))
                            {
                                throw;
                            }
                            efsState = null;
                            result.Lines.Add("EFS：本卷不支持 EFS，跳过加密（不影响内容正确性）—— " + efsError.Message);
                        }
                    }

                if (options.CancelRequested)
                {
                    for (int j = 0; j < targets.Count; j++)
                    {
                        try { if (Directory.Exists(targets[j].StagePath)) Directory.Delete(targets[j].StagePath, true); } catch (Exception) { }
                    }
                    result.Status = SyncTransaction.StatusAborted;
                    result.Message = "用户已取消同步。";
                    result.ExitCode = ExitCodesLocator.Ok;
                    output.WriteLine(result.Message);
                    return result;
                }

                Action onCommitStarted = delegate
                {
                    if (options.OnPhaseChanged != null)
                    {
                        try { options.OnPhaseChanged(JournalPhases.CommitStarted, "正在提交原子切换（此阶段不可取消）"); } catch (Exception) { }
                    }
                };

                if (options.SkipNativeHost || string.IsNullOrEmpty(chromeVersion))
                {
                    transaction = SyncTransaction.Execute(paths, backupDirectory, runId, targets, null, onCommitStarted);
                }
                else
                {
                    string chromeVersionForHost = chromeVersion;
                    transaction = SyncTransaction.Execute(paths, backupDirectory, runId, targets, delegate
                    {
                        nativeHost = NativeHostWriter.Apply(codexHome, paths.CacheParent, chromeVersionForHost, backupDirectory);
                        if (!nativeHost.Skipped && !nativeHost.Applied)
                        {
                            throw new InvalidOperationException("Chrome native host 更新失败：" + nativeHost.Reason);
                        }
                    }, onCommitStarted);
                }
                }
                finally
                {
                    EfsRestoreResult efsRestore = Efs.Restore(efsState);
                    if (efsRestore.Restored)
                    {
                        result.Lines.Add("EFS：已回到操作前状态（now=" + efsRestore.NowEncrypted + "）");
                    }
                    else
                    {
                        result.Lines.Add("EFS：needs-attention —— " + efsRestore.Message);
                        if (result.ExitCode == ExitCodesLocator.Ok || result.ExitCode == ExitCodesLocator.Error)
                        {
                            result.ExitCode = ExitCodesLocator.NeedsAttention;
                        }
                    }
                }

                result.Status = transaction.Status;
                result.Message = transaction.Message;
                for (int i = 0; i < transaction.Actions.Count; i++)
                {
                    result.Lines.Add(transaction.Actions[i]);
                }

                if (transaction.Status == SyncTransaction.StatusCommitted)
                {
                    result.ExitCode = ExitCodesLocator.Ok;
                }
                else if (transaction.Status == SyncTransaction.StatusNeedsAttention)
                {
                    result.ExitCode = ExitCodesLocator.NeedsAttention;
                }
                else
                {
                    result.ExitCode = ExitCodesLocator.Error;
                }

                for (int i = 0; i < result.Lines.Count; i++)
                {
                    output.WriteLine(result.Lines[i]);
                }
                output.WriteLine("事务状态：" + transaction.Status + "（备份：" + backupDirectory + "）");
                if (nativeHost == null)
                {
                    output.WriteLine("Chrome native host：未处理（缺 chrome 版本信息）");
                }
                else if (nativeHost.Skipped)
                {
                    output.WriteLine("Chrome native host：" + nativeHost.Reason);
                }
                else
                {
                    output.WriteLine("Chrome native host：已更新为 " + nativeHost.Reason + "（原目标：" + nativeHost.PreviousTargetPath + "）");
                }
                output.WriteLine("注意：本次未改动备份目录（备份位置见上方）。");
                output.WriteLine("Desktop 包版本：" + appxVersion);

                if (string.IsNullOrEmpty(options.SourceBundleOverride) &&
                    transaction.Status == SyncTransaction.StatusCommitted)
                {
                    DaemonSyncOutcome daemonAfter = CodexDaemonService.SyncAndVerify(codexHome, backupDirectory, output);
                    if (!daemonAfter.Success)
                    {
                        result.ExitCode = ExitCodesLocator.Error;
                        result.Message = (result.Message ?? string.Empty) + "（后台守护进程或体检异常：" + (daemonAfter.Message ?? "请查看输出") + "）";
                    }
                }
                return result;
            }
            catch (Exception ex)
            {
                result.Message = ex.Message;
                result.Status = "error";
                result.ExitCode = ExitCodesLocator.Error;
                error.WriteLine("同步失败：" + ex.Message);
                return result;
            }
        }

        private static string DescribeLocking(List<LockingProcess> locking)
        {
            List<string> parts = new List<string>();
            for (int i = 0; i < locking.Count; i++)
            {
                parts.Add(locking[i].Name + "(" + locking[i].Pid.ToString(CultureInfo.InvariantCulture) + ")");
            }
            return string.Join(", ", parts.ToArray());
        }

        private static bool MarketplaceIsCurrent(string sourceBundle, string marketBundle)
        {
            if (!Directory.Exists(marketBundle)) { return false; }
            string diagnostics;
            List<PluginRef> expected = PluginInventory.ReadExpectedPlugins(sourceBundle, marketBundle,
                PluginInventory.ReadBundle(sourceBundle), out diagnostics);
            if (!string.IsNullOrEmpty(diagnostics) &&
                !diagnostics.StartsWith("expected-source=", StringComparison.Ordinal))
            {
                // 期望集合无法确定时按"需要同步"处理，交给事务做完整校验
                return false;
            }
            List<PluginRef> local = PluginInventory.ReadBundle(marketBundle);
            if (expected.Count != local.Count) { return false; }
            for (int i = 0; i < expected.Count; i++)
            {
                if (expected[i].Name != local[i].Name || expected[i].Version != local[i].Version)
                {
                    return false;
                }
            }
            return true;
        }

        private static int CountFiles(string directory)
        {
            if (!Directory.Exists(directory)) { return 0; }
            return Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Length;
        }
    }
}
