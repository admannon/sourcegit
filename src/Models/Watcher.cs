using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SourceGit.Models
{
    public class Watcher : IDisposable
    {
        public class LockContext : IDisposable
        {
            public LockContext(Watcher target)
            {
                _target = target;
                Interlocked.Increment(ref _target._lockCount);
            }

            public void Dispose()
            {
                Interlocked.Decrement(ref _target._lockCount);
            }

            private Watcher _target;
        }

        public Watcher(IRepository repo, string fullpath, string gitDir)
        {
            _repo = repo;
            _root = new DirectoryInfo(fullpath).FullName;
            _watchers = new List<FileSystemWatcher>();
            _timer = new Timer(Tick, null, 100, 100);

            // On Windows, FileSystemWatcher does not reliably receive Linux-side events on \\wsl.localhost / \\wsl$
            // and re-arming it synchronously inside Error causes crash 0xC0000005 (#2977).
            // Use a dedicated Linux-side watcher (inotifywait with lightweight polling fallback) instead.
            if (OperatingSystem.IsWindows() &&
                Native.WSL.TryParseWslPath(fullpath, out var distro, out var linuxRoot) &&
                Native.WSL.IsAvailable)
            {
                _isWslWatcher = true;
                var linuxGitDir = Native.WSL.ConvertWindowsPathToWSL(gitDir, distro);
                var cts = new CancellationTokenSource();
                _wslCts = cts;
                _ = Task.Run(() => RunWslWatcherLoopAsync(distro, linuxRoot, linuxGitDir, cts));
                return;
            }

            var testGitDir = new DirectoryInfo(Path.Combine(fullpath, ".git")).FullName;
            var desiredDir = new DirectoryInfo(gitDir).FullName;
            if (testGitDir.Equals(desiredDir, StringComparison.Ordinal))
            {
                var combined = new FileSystemWatcher();
                combined.Path = fullpath;
                combined.Filter = "*";
                combined.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.FileName;
                combined.IncludeSubdirectories = true;
                if (OperatingSystem.IsWindows())
                    combined.InternalBufferSize = 64 * 1024;
                combined.Created += OnRepositoryChanged;
                combined.Renamed += OnRepositoryChanged;
                combined.Changed += OnRepositoryChanged;
                combined.Deleted += OnRepositoryChanged;
                combined.Error += OnWatcherError;
                combined.EnableRaisingEvents = false;

                _watchers.Add(combined);
            }
            else
            {
                var wc = new FileSystemWatcher();
                wc.Path = fullpath;
                wc.Filter = "*";
                wc.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.FileName;
                wc.IncludeSubdirectories = true;
                if (OperatingSystem.IsWindows())
                    wc.InternalBufferSize = 64 * 1024;
                wc.Created += OnWorkingCopyChanged;
                wc.Renamed += OnWorkingCopyChanged;
                wc.Changed += OnWorkingCopyChanged;
                wc.Deleted += OnWorkingCopyChanged;
                wc.Error += OnWatcherError;
                wc.EnableRaisingEvents = false;

                var git = new FileSystemWatcher();
                git.Path = gitDir;
                git.Filter = "*";
                git.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.FileName;
                git.IncludeSubdirectories = true;
                if (OperatingSystem.IsWindows())
                    git.InternalBufferSize = 64 * 1024;
                git.Created += OnGitDirChanged;
                git.Renamed += OnGitDirChanged;
                git.Changed += OnGitDirChanged;
                git.Deleted += OnGitDirChanged;
                git.Error += OnWatcherError;
                git.EnableRaisingEvents = false;

                _watchers.Add(wc);
                _watchers.Add(git);
            }

            // Starts filesystem watchers in another thread to avoid UI blocking
            Task.Run(() =>
            {
                foreach (var watcher in _watchers)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        return;

                    try
                    {
                        watcher.EnableRaisingEvents = true;
                    }
                    catch
                    {
                        // May fail if disposed or the path is temporarily unavailable. Retry once.
                        try
                        {
                            Thread.Sleep(500);
                            if (Volatile.Read(ref _disposed) == 0)
                                watcher.EnableRaisingEvents = true;
                        }
                        catch
                        {
                            // Give up. Manual refresh (F5) still works.
                        }
                    }
                }
            });
        }

        public bool IsWslWatcher => _isWslWatcher;

        public IDisposable Lock()
        {
            return new LockContext(this);
        }

        /// <summary>
        /// Triggers a debounced refresh check (used e.g. when the application window regains focus for WSL repos).
        /// </summary>
        public void RequestRefreshIfNeeded()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            var desired = DateTime.Now.AddMilliseconds(300).ToFileTime();
            Interlocked.Exchange(ref _updateBranch, desired);
            Interlocked.Exchange(ref _updateWC, desired);
            Interlocked.Exchange(ref _updateTags, desired);
            Interlocked.Exchange(ref _updateStashes, desired);
            if (_repo.MayHaveSubmodules())
                Interlocked.Exchange(ref _updateSubmodules, desired);
        }

        public void MarkBranchUpdated()
        {
            Interlocked.Exchange(ref _updateBranch, 0);
            Interlocked.Exchange(ref _updateWC, 0);
        }

        public void MarkTagUpdated()
        {
            Interlocked.Exchange(ref _updateTags, 0);
        }

        public void MarkWorkingCopyUpdated()
        {
            Interlocked.Exchange(ref _updateWC, 0);
        }

        public void MarkStashUpdated()
        {
            Interlocked.Exchange(ref _updateStashes, 0);
        }

        public void MarkSubmodulesUpdated()
        {
            Interlocked.Exchange(ref _updateSubmodules, 0);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                _wslCts?.Cancel();
            }
            catch
            {
                // Ignore cancellation errors.
            }

            Native.WSL.TrackedWslProcess tracking;
            lock (_wslProcLock)
            {
                tracking = _wslTracking;
                _wslTracking = null;
            }

            // Closing stdin delivers EOF to the Linux watcher watchdog so inotifywait/polling exits cleanly
            // inside WSL2; RequestStopAsync then waits briefly off-UI-thread before force-killing wsl.exe.
            tracking?.RequestStopAsync(graceMs: 500);

            foreach (var watcher in _watchers)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch
                {
                    // Ignore dispose errors.
                }
            }

            _watchers.Clear();
            _timer?.Dispose();
            _timer = null;
        }

        private async Task RunWslWatcherLoopAsync(string distro, string linuxRoot, string linuxGitDir, CancellationTokenSource cts)
        {
            var token = cts.Token;
            var script = Native.WSL.BuildWatcherScript(linuxRoot, linuxGitDir);
            var normalizedRoot = linuxRoot.TrimEnd('/');
            var normalizedGitDir = linuxGitDir.TrimEnd('/');

            var retryDelayMs = 2000;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var start = new ProcessStartInfo
                    {
                        FileName = "wsl.exe",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        // Keep stdin open until Dispose/crash so the Linux watchdog receives EOF on shutdown.
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    };

                    foreach (var arg in Native.WSL.BuildWslProcessArgs(distro, null, "sh", ["-c", script]))
                        start.ArgumentList.Add(arg);

                    Native.WSL.TrackedWslProcess tracking = null;
                    try
                    {
                        using var proc = new Process { StartInfo = start };
                        lock (_wslProcLock)
                        {
                            if (token.IsCancellationRequested)
                                return;

                            if (!proc.Start())
                                return;

                            tracking = Native.WSL.TrackProcess(proc, _root, closeStdInOnStop: true);
                            _wslTracking = tracking;
                        }

                        proc.ErrorDataReceived += (_, _) => { };
                        proc.BeginErrorReadLine();

                        var startedAt = DateTime.UtcNow;

                        while (!token.IsCancellationRequested)
                        {
                            var line = await proc.StandardOutput.ReadLineAsync(token).ConfigureAwait(false);
                            if (line == null)
                                break;

                            HandleWslWatcherLine(line, normalizedRoot, normalizedGitDir);
                        }

                        if (token.IsCancellationRequested)
                            tracking?.RequestStopAsync(graceMs: 500);

                        if (DateTime.UtcNow - startedAt > TimeSpan.FromSeconds(30))
                            retryDelayMs = 2000;
                    }
                    catch (OperationCanceledException)
                    {
                        tracking?.RequestStopAsync(graceMs: 500);
                        return;
                    }
                    catch
                    {
                        // Fall through to retry with backoff.
                    }
                    finally
                    {
                        lock (_wslProcLock)
                        {
                            if (ReferenceEquals(_wslTracking, tracking))
                                _wslTracking = null;
                        }

                        // Untrack BEFORE `using var proc` disposes the Process handle.
                        tracking?.Dispose();
                    }

                    if (token.IsCancellationRequested)
                        return;

                    try
                    {
                        await Task.Delay(retryDelayMs, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    retryDelayMs = Math.Min(retryDelayMs * 2, 30000);
                }
            }
            finally
            {
                lock (_wslProcLock)
                {
                    if (ReferenceEquals(_wslCts, cts))
                        _wslCts = null;
                }

                cts.Dispose();
            }
        }

        private void HandleWslWatcherLine(string line, string normalizedRoot, string normalizedGitDir)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;

            if (line.Equals("POLL:GIT", StringComparison.Ordinal))
            {
                var desired = DateTime.Now.AddMilliseconds(500).ToFileTime();
                Interlocked.Exchange(ref _updateBranch, desired);
                Interlocked.Exchange(ref _updateTags, desired);
                Interlocked.Exchange(ref _updateStashes, desired);
                if (_repo.MayHaveSubmodules())
                    Interlocked.Exchange(ref _updateSubmodules, desired);
                return;
            }

            if (line.Equals("POLL:WC", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _updateWC, DateTime.Now.AddMilliseconds(500).ToFileTime());
                return;
            }

            if (!line.StartsWith("PATH:", StringComparison.Ordinal))
                return;

            var changedPath = line[5..].Trim().Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrEmpty(changedPath))
                return;

            if (changedPath.Equals(normalizedGitDir, StringComparison.Ordinal) ||
                changedPath.Equals(normalizedRoot, StringComparison.Ordinal))
                return;

            if (changedPath.StartsWith(normalizedGitDir + "/", StringComparison.Ordinal))
            {
                var relGit = changedPath[(normalizedGitDir.Length + 1)..];
                HandleGitDirFileChanged(relGit);
                return;
            }

            if (changedPath.StartsWith(normalizedRoot + "/", StringComparison.Ordinal))
            {
                var rel = changedPath[(normalizedRoot.Length + 1)..];
                if (rel.Equals(".git", StringComparison.Ordinal) || rel.EndsWith("/.git", StringComparison.Ordinal))
                    return;

                if (rel.StartsWith(".git/", StringComparison.Ordinal))
                    HandleGitDirFileChanged(rel[5..]);
                else
                    HandleWorkingCopyFileChanged(rel, Path.Combine(_root, rel), isWslEvent: true);
            }
        }

        private void Tick(object sender)
        {
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _lockCount) > 0)
                return;

            var now = DateTime.Now.ToFileTime();
            var refreshCommits = false;
            var refreshSubmodules = false;
            var refreshWC = false;

            var oldUpdateBranch = Interlocked.Exchange(ref _updateBranch, -1);
            if (oldUpdateBranch > 0)
            {
                if (now > oldUpdateBranch)
                {
                    refreshCommits = true;
                    refreshSubmodules = _repo.MayHaveSubmodules();
                    refreshWC = true;

                    _repo.RefreshBranches();
                    _repo.RefreshWorktrees();
                }
                else
                {
                    Interlocked.CompareExchange(ref _updateBranch, oldUpdateBranch, -1);
                }
            }

            if (refreshWC)
            {
                Interlocked.Exchange(ref _updateWC, -1);
                _repo.RefreshWorkingCopyChanges();
            }
            else
            {
                var oldUpdateWC = Interlocked.Exchange(ref _updateWC, -1);
                if (oldUpdateWC > 0)
                {
                    if (now > oldUpdateWC)
                        _repo.RefreshWorkingCopyChanges();
                    else
                        Interlocked.CompareExchange(ref _updateWC, oldUpdateWC, -1);
                }
            }

            if (refreshSubmodules)
            {
                Interlocked.Exchange(ref _updateSubmodules, -1);
                _repo.RefreshSubmodules();
            }
            else
            {
                var oldUpdateSubmodule = Interlocked.Exchange(ref _updateSubmodules, -1);
                if (oldUpdateSubmodule > 0)
                {
                    if (now > oldUpdateSubmodule)
                        _repo.RefreshSubmodules();
                    else
                        Interlocked.CompareExchange(ref _updateSubmodules, oldUpdateSubmodule, -1);
                }
            }

            var oldUpdateStashes = Interlocked.Exchange(ref _updateStashes, -1);
            if (oldUpdateStashes > 0)
            {
                if (now > oldUpdateStashes)
                    _repo.RefreshStashes();
                else
                    Interlocked.CompareExchange(ref _updateStashes, oldUpdateStashes, -1);
            }

            var oldUpdateTags = Interlocked.Exchange(ref _updateTags, -1);
            if (oldUpdateTags > 0)
            {
                if (now > oldUpdateTags)
                {
                    refreshCommits = true;
                    _repo.RefreshTags();
                }
                else
                {
                    Interlocked.CompareExchange(ref _updateTags, oldUpdateTags, -1);
                }
            }

            if (refreshCommits)
                _repo.RefreshCommits();
        }

        private void OnRepositoryChanged(object o, FileSystemEventArgs e)
        {
            try
            {
                if (string.IsNullOrEmpty(e.Name) || e.Name.Equals(".git", StringComparison.Ordinal))
                    return;

                var name = e.Name.Replace('\\', '/').TrimEnd('/');
                if (name.EndsWith("/.git", StringComparison.Ordinal))
                    return;

                if (name.StartsWith(".git/", StringComparison.Ordinal))
                    HandleGitDirFileChanged(name.Substring(5));
                else
                    HandleWorkingCopyFileChanged(name, e.FullPath);
            }
            catch
            {
                // Never let an exception escape on the FileSystemWatcher thread.
            }
        }

        /// <summary>
        ///     The internal buffer overflowed (a large fetch or checkout writes thousands of files), so
        ///     some events were dropped and we cannot know which. Reload everything once things settle.
        /// </summary>
        private void OnWatcherError(object o, ErrorEventArgs e)
        {
            // Never toggle EnableRaisingEvents synchronously inside the Error callback:
            // on Windows UNC/network paths it can recurse into an access violation (0xC0000005, #2977).
            if (o is FileSystemWatcher watcher && Volatile.Read(ref _disposed) == 0 && Interlocked.CompareExchange(ref _rearming, 1, 0) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(500).ConfigureAwait(false);
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            watcher.EnableRaisingEvents = false;
                            await Task.Delay(250).ConfigureAwait(false);
                            if (Volatile.Read(ref _disposed) == 0)
                                watcher.EnableRaisingEvents = true;
                        }
                    }
                    catch
                    {
                        // The watcher may be disposed or the path permanently gone.
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _rearming, 0);
                    }
                });
            }

            var desired = DateTime.Now.AddSeconds(1).ToFileTime();
            Interlocked.Exchange(ref _updateBranch, desired);
            Interlocked.Exchange(ref _updateTags, desired);
            Interlocked.Exchange(ref _updateStashes, desired);
            Interlocked.Exchange(ref _updateWC, desired);
            if (_repo.MayHaveSubmodules())
                Interlocked.Exchange(ref _updateSubmodules, desired);
        }

        private void OnGitDirChanged(object o, FileSystemEventArgs e)
        {
            try
            {
                if (string.IsNullOrEmpty(e.Name))
                    return;

                var name = e.Name.Replace('\\', '/').TrimEnd('/');
                HandleGitDirFileChanged(name);
            }
            catch
            {
                // Never let an exception escape on the FileSystemWatcher thread.
            }
        }

        private void OnWorkingCopyChanged(object o, FileSystemEventArgs e)
        {
            try
            {
                if (string.IsNullOrEmpty(e.Name))
                    return;

                var name = e.Name.Replace('\\', '/').TrimEnd('/');
                if (name.Equals(".git", StringComparison.Ordinal) ||
                    name.StartsWith(".git/", StringComparison.Ordinal) ||
                    name.EndsWith("/.git", StringComparison.Ordinal))
                    return;

                HandleWorkingCopyFileChanged(name, e.FullPath);
            }
            catch
            {
                // Never let an exception escape on the FileSystemWatcher thread.
            }
        }

        private void HandleGitDirFileChanged(string name)
        {
            if (name.Contains("fsmonitor--daemon/", StringComparison.Ordinal) ||
                name.EndsWith(".lock", StringComparison.Ordinal) ||
                name.StartsWith("lfs/", StringComparison.Ordinal))
                return;

            if (name.StartsWith("modules", StringComparison.Ordinal))
            {
                if (name.EndsWith("/HEAD", StringComparison.Ordinal) ||
                    name.EndsWith("/ORIG_HEAD", StringComparison.Ordinal))
                {
                    var desired = DateTime.Now.AddSeconds(1).ToFileTime();
                    Interlocked.Exchange(ref _updateSubmodules, desired);
                    Interlocked.Exchange(ref _updateWC, desired);
                }
            }
            else if (name.Equals("MERGE_HEAD", StringComparison.Ordinal) ||
                name.Equals("AUTO_MERGE", StringComparison.Ordinal))
            {
                if (_repo.MayHaveSubmodules())
                    Interlocked.Exchange(ref _updateSubmodules, DateTime.Now.AddSeconds(1).ToFileTime());
            }
            else if (name.StartsWith("refs/tags", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _updateTags, DateTime.Now.AddSeconds(.5).ToFileTime());
            }
            else if (name.StartsWith("refs/stash", StringComparison.Ordinal) || name.Equals("logs/refs/stash", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _updateStashes, DateTime.Now.AddSeconds(.5).ToFileTime());
            }
            else if (name.Equals("HEAD", StringComparison.Ordinal) ||
                name.Equals("BISECT_START", StringComparison.Ordinal) ||
                name.StartsWith("refs/heads/", StringComparison.Ordinal) ||
                name.StartsWith("refs/remotes/", StringComparison.Ordinal) ||
                (name.StartsWith("worktrees/", StringComparison.Ordinal) && name.EndsWith("/HEAD", StringComparison.Ordinal)))
            {
                Interlocked.Exchange(ref _updateBranch, DateTime.Now.AddSeconds(.5).ToFileTime());
            }
            else if (name.Equals("packed-refs", StringComparison.Ordinal))
            {
                var desired = DateTime.Now.AddSeconds(.5).ToFileTime();
                Interlocked.Exchange(ref _updateBranch, desired);
                Interlocked.Exchange(ref _updateTags, desired);
            }
            else if (name.StartsWith("reftable/", StringComparison.Ordinal))
            {
                var desired = DateTime.Now.AddSeconds(.5).ToFileTime();
                Interlocked.Exchange(ref _updateBranch, desired);
                Interlocked.Exchange(ref _updateTags, desired);
                Interlocked.Exchange(ref _updateStashes, desired);
            }
            else if (name.StartsWith("objects/", StringComparison.Ordinal) || name.Equals("index", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _updateWC, DateTime.Now.AddSeconds(1).ToFileTime());
            }
        }

        private void HandleWorkingCopyFileChanged(string name, string fullpath, bool isWslEvent = false)
        {
            if (name.StartsWith(".vs/", StringComparison.Ordinal))
                return;

            if (name.Equals(".gitmodules", StringComparison.Ordinal))
            {
                var desired = DateTime.Now.AddSeconds(1).ToFileTime();
                Interlocked.Exchange(ref _updateSubmodules, desired);
                Interlocked.Exchange(ref _updateWC, desired);
                return;
            }

            if (_repo.MayHaveSubmodules() && !isWslEvent)
            {
                var dir = Directory.Exists(fullpath) ? fullpath : Path.GetDirectoryName(fullpath);
                if (IsInSubmodule(dir))
                {
                    Interlocked.Exchange(ref _updateSubmodules, DateTime.Now.AddSeconds(1).ToFileTime());
                    return;
                }
            }
            else if (_repo.MayHaveSubmodules() && isWslEvent)
            {
                Interlocked.Exchange(ref _updateSubmodules, DateTime.Now.AddSeconds(1).ToFileTime());
            }

            Interlocked.Exchange(ref _updateWC, DateTime.Now.AddSeconds(1).ToFileTime());
        }

        private bool IsInSubmodule(string folder)
        {
            if (string.IsNullOrEmpty(folder) || folder.Equals(_root, StringComparison.Ordinal))
                return false;

            if (File.Exists($"{folder}/.git"))
                return true;

            return IsInSubmodule(Path.GetDirectoryName(folder));
        }

        private readonly IRepository _repo;
        private readonly string _root;
        private readonly bool _isWslWatcher;
        private List<FileSystemWatcher> _watchers;
        private Timer _timer;
        private CancellationTokenSource _wslCts;
        private Native.WSL.TrackedWslProcess _wslTracking;
        private readonly object _wslProcLock = new();

        private int _disposed;
        private int _rearming;
        private long _lockCount;
        private long _updateWC;
        private long _updateBranch;
        private long _updateSubmodules;
        private long _updateStashes;
        private long _updateTags;
    }
}
