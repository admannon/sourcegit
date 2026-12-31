using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SourceGit.Native
{
    /// <summary>
    /// WSL (Windows Subsystem for Linux) integration utilities.
    /// Pure path/argument/parsing helpers are cross-platform so they can be unit-tested on any OS;
    /// process invocation helpers run only on Windows.
    /// </summary>
    public static partial class WSL
    {
        public readonly record struct CachedProbe<T>(bool Found, T Value, DateTime CheckedAtUtc);

        /// <summary>
        /// Tracks a live `wsl.exe` (or test subprocess) so SourceGit can deliver stdin EOF for graceful
        /// Linux-side cleanup and terminate any stragglers when a repo tab closes or the app exits.
        /// </summary>
        public sealed class TrackedWslProcess : IDisposable
        {
            internal readonly object Sync = new();
            internal readonly Process Process;
            internal readonly string RepoPath;
            internal readonly bool CloseStdInOnStop;
            internal bool Disposed;
            internal bool StopRequested;
            private readonly int _id;
            private bool _stdInClosed;

            internal TrackedWslProcess(int id, Process process, string repoPath, bool closeStdInOnStop)
            {
                _id = id;
                Process = process;
                RepoPath = repoPath;
                CloseStdInOnStop = closeStdInOnStop;
            }

            internal void CloseStdInIfNeeded()
            {
                lock (Sync)
                {
                    if (Disposed || _stdInClosed || !CloseStdInOnStop)
                        return;

                    _stdInClosed = true;
                    try
                    {
                        if (!Process.HasExited)
                            Process.StandardInput.Close();
                    }
                    catch
                    {
                        // Ignore errors if stdin is already closed or the process exited.
                    }
                }
            }

            internal bool IsAlive()
            {
                lock (Sync)
                {
                    if (Disposed)
                        return false;

                    try
                    {
                        return !Process.HasExited;
                    }
                    catch
                    {
                        return false;
                    }
                }
            }

            internal void KillTree()
            {
                lock (Sync)
                {
                    if (Disposed)
                        return;

                    try
                    {
                        if (!Process.HasExited)
                            Process.Kill(true);
                    }
                    catch
                    {
                        // Ignore errors if the process already exited.
                    }
                }
            }

            /// <summary>
            /// Closes stdin immediately to trigger graceful EOF shutdown, then force-kills after <paramref name="graceMs"/>
            /// on a background task so UI callers never block.
            /// </summary>
            public void RequestStopAsync(int graceMs = 500)
            {
                lock (Sync)
                {
                    if (Disposed || StopRequested)
                        return;

                    StopRequested = true;
                }

                CloseStdInIfNeeded();
                _ = Task.Run(() => StopTrackedProcesses([this], graceMs));
            }

            public void Dispose()
            {
                lock (Sync)
                {
                    if (Disposed)
                        return;

                    Disposed = true;
                }

                _activeProcesses.TryRemove(new KeyValuePair<int, TrackedWslProcess>(_id, this));
            }
        }

        private static readonly object _globalProbeLock = new();
        private static bool? _isWSLAvailable = null;
        private static string _defaultDistro = null;
        private static readonly ConcurrentDictionary<string, object> _distroLocks = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, CachedProbe<string>> _gitPathCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, CachedProbe<string>> _mountRootCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, CachedProbe<string>> _sshAuthSockCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, CachedProbe<bool>> _credentialHelperCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, CachedProbe<string>> _gcmPathCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, CachedProbe<string>> _shellPathCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<int, TrackedWslProcess> _activeProcesses = new();
        private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromMinutes(10);

        private static object GetDistroLock(string key) => _distroLocks.GetOrAdd(key, static _ => new object());

        /// <summary>
        /// Checks whether <paramref name="candidatePath"/> matches <paramref name="directoryPath"/> or lies beneath it.
        /// </summary>
        public static bool IsPathUnderDirectory(string candidatePath, string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(directoryPath))
                return false;

            var normalizedCandidate = candidatePath.Replace('\\', '/').TrimEnd('/');
            var normalizedDir = directoryPath.Replace('\\', '/').TrimEnd('/');
            if (normalizedDir.Length == 0 || normalizedCandidate.Length == 0)
                return false;

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (normalizedCandidate.Equals(normalizedDir, comparison))
                return true;

            return normalizedCandidate.StartsWith(normalizedDir + "/", comparison);
        }

        /// <summary>
        /// Registers a started process for lifecycle cleanup on repository close and application exit.
        /// Always dispose the returned handle BEFORE disposing <paramref name="proc"/>.
        /// </summary>
        public static TrackedWslProcess TrackProcess(Process proc, string repoPath = null, bool closeStdInOnStop = false)
        {
            if (proc == null)
                return null;

            int id;
            try
            {
                id = proc.Id;
            }
            catch
            {
                return null;
            }

            var entry = new TrackedWslProcess(id, proc, repoPath, closeStdInOnStop);
            _activeProcesses[id] = entry;
            return entry;
        }

        /// <summary>
        /// Gracefully stops and terminates all tracked WSL processes bound to <paramref name="repoPath"/>.
        /// Stdin EOF is sent immediately; grace waiting and force-kill run asynchronously so UI stays responsive.
        /// </summary>
        public static void TerminateProcessesForPath(string repoPath, int graceMs = 500)
        {
            if (string.IsNullOrWhiteSpace(repoPath) || _activeProcesses.IsEmpty)
                return;

            var targets = new List<TrackedWslProcess>();
            foreach (var entry in _activeProcesses.Values)
            {
                if (!string.IsNullOrWhiteSpace(entry.RepoPath) && IsPathUnderDirectory(entry.RepoPath, repoPath))
                    targets.Add(entry);
            }

            if (targets.Count == 0)
                return;

            foreach (var entry in targets)
                entry.CloseStdInIfNeeded();

            _ = Task.Run(() => StopTrackedProcesses(targets, graceMs));
        }

        /// <summary>
        /// Gracefully stops and terminates all tracked WSL processes using a shared grace deadline.
        /// Safe to call multiple times (e.g. from desktop.Exit and ProcessExit).
        /// </summary>
        public static void TerminateAllProcesses(int graceMs = 800)
        {
            if (_activeProcesses.IsEmpty)
                return;

            var targets = _activeProcesses.Values.ToList();
            if (targets.Count == 0)
                return;

            foreach (var entry in targets)
                entry.CloseStdInIfNeeded();

            StopTrackedProcesses(targets, graceMs);
        }

        private static void StopTrackedProcesses(List<TrackedWslProcess> targets, int graceMs)
        {
            if (targets == null || targets.Count == 0)
                return;

            if (graceMs > 0)
            {
                var deadline = DateTime.UtcNow.AddMilliseconds(graceMs);
                while (DateTime.UtcNow < deadline)
                {
                    var anyAlive = false;
                    foreach (var entry in targets)
                    {
                        if (entry.IsAlive())
                        {
                            anyAlive = true;
                            break;
                        }
                    }

                    if (!anyAlive)
                        return;

                    Thread.Sleep(25);
                }
            }

            foreach (var entry in targets)
                entry.KillTree();
        }

        /// <summary>
        /// Clears all cached WSL availability, distro, git path, mount root, SSH agent, credential helper, and shell PATH probes.
        /// </summary>
        public static void ResetCaches()
        {
            lock (_globalProbeLock)
            {
                _isWSLAvailable = null;
                _defaultDistro = null;
            }
            _gitPathCache.Clear();
            _mountRootCache.Clear();
            _sshAuthSockCache.Clear();
            _credentialHelperCache.Clear();
            _gcmPathCache.Clear();
            _shellPathCache.Clear();
        }

        /// <summary>
        /// Check if WSL is available on the system.
        /// </summary>
        public static bool IsAvailable
        {
            get
            {
                if (!OperatingSystem.IsWindows())
                    return false;

                if (_isWSLAvailable.HasValue)
                    return _isWSLAvailable.Value;

                lock (_globalProbeLock)
                {
                    if (_isWSLAvailable.HasValue)
                        return _isWSLAvailable.Value;

                    _isWSLAvailable = CheckWSLAvailability();
                    return _isWSLAvailable.Value;
                }
            }
        }

        /// <summary>
        /// Get the default WSL distribution name.
        /// </summary>
        public static string DefaultDistro
        {
            get
            {
                if (!OperatingSystem.IsWindows())
                    return null;

                if (_defaultDistro != null)
                    return _defaultDistro;

                lock (_globalProbeLock)
                {
                    if (_defaultDistro != null)
                        return _defaultDistro;

                    _defaultDistro = GetDefaultDistribution();
                    return _defaultDistro;
                }
            }
        }

        /// <summary>
        /// Parses a WSL UNC path (\\wsl.localhost\distro\..., //wsl.localhost/distro/..., \\wsl$\distro\..., //wsl$/distro/...).
        /// </summary>
        public static bool TryParseWslPath(string path, out string distro, out string linuxPath)
        {
            distro = null;
            linuxPath = null;

            if (string.IsNullOrWhiteSpace(path))
                return false;

            var normalized = path.Replace('\\', '/');
            var match = REG_WSL_PATH().Match(normalized);
            if (!match.Success)
                return false;

            distro = match.Groups[1].Value;
            var rest = match.Groups[2].Value;
            linuxPath = string.IsNullOrEmpty(rest) ? "/" : "/" + rest.TrimStart('/');
            return !string.IsNullOrEmpty(distro);
        }

        /// <summary>
        /// Check if a path is a WSL UNC path (supports both forward and back slashes).
        /// </summary>
        public static bool IsWSLPath(string path)
        {
            return TryParseWslPath(path, out _, out _);
        }

        /// <summary>
        /// Parses a WSL git executable specification of the form `wsl:&lt;distro&gt;:&lt;path&gt;`.
        /// </summary>
        public static bool TryParseWslGitSpec(string spec, out string distro, out string gitPath)
        {
            distro = null;
            gitPath = null;

            if (string.IsNullOrWhiteSpace(spec) || !spec.StartsWith("wsl:", StringComparison.OrdinalIgnoreCase))
                return false;

            var parts = spec.Split(':', 3);
            if (parts.Length < 2)
                return false;

            distro = parts[1].Trim();
            gitPath = parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2].Trim() : "git";
            return true;
        }

        /// <summary>
        /// Formats a WSL git executable specification `wsl:&lt;distro&gt;:&lt;path&gt;`.
        /// </summary>
        public static string FormatWslGitSpec(string distro, string gitPath)
        {
            return $"wsl:{distro ?? string.Empty}:{(string.IsNullOrWhiteSpace(gitPath) ? "git" : gitPath.Trim())}";
        }

        /// <summary>
        /// Normalizes an automount root (e.g. "/mnt" -> "/mnt/").
        /// </summary>
        public static string NormalizeMountRoot(string mountRoot)
        {
            if (string.IsNullOrWhiteSpace(mountRoot))
                return "/mnt/";

            var trimmed = mountRoot.Trim().Replace('\\', '/');
            if (!trimmed.StartsWith('/'))
                trimmed = "/" + trimmed;
            if (!trimmed.EndsWith('/'))
                trimmed += "/";
            return trimmed;
        }

        /// <summary>
        /// Parses `[automount] root = ...` from `/etc/wsl.conf` content.
        /// </summary>
        public static string ParseAutomountRoot(string wslConfContent)
        {
            if (string.IsNullOrWhiteSpace(wslConfContent))
                return "/mnt/";

            var inAutomount = false;
            var lines = wslConfContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                    continue;

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    var section = line[1..^1].Trim();
                    inAutomount = section.Equals("automount", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inAutomount)
                    continue;

                var eqIdx = line.IndexOf('=');
                if (eqIdx <= 0)
                    continue;

                var key = line[..eqIdx].Trim();
                if (!key.Equals("root", StringComparison.OrdinalIgnoreCase))
                    continue;

                var value = line[(eqIdx + 1)..].Trim().Trim('"', '\'');
                return NormalizeMountRoot(value);
            }

            return "/mnt/";
        }

        /// <summary>
        /// Convert a Windows or WSL UNC path to a Linux path inside WSL.
        /// </summary>
        public static string ConvertWindowsPathToWSL(string windowsPath, string distro = null, string mountRoot = null)
        {
            if (string.IsNullOrEmpty(windowsPath))
                return windowsPath;

            if (TryParseWslPath(windowsPath, out _, out var wslLinuxPath))
                return wslLinuxPath;

            // Already a POSIX absolute path (not a //server UNC path)
            if (windowsPath.StartsWith('/') && !windowsPath.StartsWith("//", StringComparison.Ordinal))
                return windowsPath;

            // Convert Windows drive path (e.g. C:\Users\... or C:/Users/...)
            if (windowsPath.Length >= 2 && char.IsAsciiLetter(windowsPath[0]) && windowsPath[1] == ':')
            {
                var resolvedRoot = mountRoot ?? (OperatingSystem.IsWindows() && !string.IsNullOrEmpty(distro) ? GetMountRoot(distro) : "/mnt/");
                resolvedRoot = NormalizeMountRoot(resolvedRoot);

                var driveLetter = char.ToLowerInvariant(windowsPath[0]);
                var pathPart = windowsPath[2..].Replace('\\', '/');
                if (string.IsNullOrEmpty(pathPart))
                    return $"{resolvedRoot}{driveLetter}";

                if (!pathPart.StartsWith('/'))
                    pathPart = "/" + pathPart;

                return $"{resolvedRoot}{driveLetter}{pathPart}";
            }

            return windowsPath;
        }

        /// <summary>
        /// Convert a WSL Linux path to a Windows path (drive path for automounted drives, otherwise \\wsl.localhost\&lt;distro&gt;\...).
        /// </summary>
        public static string ConvertWSLPathToWindows(string wslPath, string distro = null, string mountRoot = null)
        {
            if (string.IsNullOrEmpty(wslPath))
                return wslPath;

            if (IsWSLPath(wslPath))
                return wslPath.Replace('/', '\\');

            // Already a Windows drive path
            if (wslPath.Length >= 2 && char.IsAsciiLetter(wslPath[0]) && wslPath[1] == ':')
                return wslPath;

            var useDistro = !string.IsNullOrWhiteSpace(distro) ? distro : (OperatingSystem.IsWindows() ? DefaultDistro : null);
            if (string.IsNullOrWhiteSpace(useDistro))
                useDistro = "Ubuntu";

            var resolvedRoot = mountRoot ?? (OperatingSystem.IsWindows() ? GetMountRoot(useDistro) : "/mnt/");
            resolvedRoot = NormalizeMountRoot(resolvedRoot);

            // Convert <mountRoot><drive>[/...] -> <DRIVE>:\...
            // Only match an exact single ASCII drive letter followed by '/' or end-of-string (avoids /mnt/foo -> F:\o!).
            if (wslPath.StartsWith(resolvedRoot, StringComparison.OrdinalIgnoreCase) && wslPath.Length > resolvedRoot.Length)
            {
                var driveChar = wslPath[resolvedRoot.Length];
                var nextIdx = resolvedRoot.Length + 1;
                if (char.IsAsciiLetter(driveChar) && (nextIdx == wslPath.Length || wslPath[nextIdx] == '/'))
                {
                    var driveLetter = char.ToUpperInvariant(driveChar);
                    var rest = nextIdx < wslPath.Length ? wslPath[nextIdx..].Replace('/', '\\') : "\\";
                    return $"{driveLetter}:{rest}";
                }
            }

            if (wslPath.StartsWith('/'))
            {
                var pathPart = wslPath.TrimStart('/').Replace('/', '\\');
                return string.IsNullOrEmpty(pathPart)
                    ? $@"\\wsl.localhost\{useDistro}"
                    : $@"\\wsl.localhost\{useDistro}\{pathPart}";
            }

            return wslPath;
        }

        /// <summary>
        /// Splits a pre-formatted command-line string (using SourceGit's double-quote escaping rules)
        /// into discrete argv tokens suitable for ProcessStartInfo.ArgumentList.
        /// Preserves literal $, %, backticks, single quotes, backslashes outside quotes, and UTF-8 characters.
        /// </summary>
        public static List<string> SplitCommandLineArgs(string cmdLine)
        {
            var args = new List<string>();
            if (string.IsNullOrEmpty(cmdLine))
                return args;

            var current = new StringBuilder();
            var inQuotes = false;
            var hasToken = false;

            for (var i = 0; i < cmdLine.Length; i++)
            {
                var c = cmdLine[i];

                if (inQuotes)
                {
                    if (c == '\\' && i + 1 < cmdLine.Length)
                    {
                        var next = cmdLine[i + 1];
                        if (next == '"')
                        {
                            current.Append('"');
                            i++;
                            continue;
                        }

                        if (next == '\\')
                        {
                            var lookahead = i + 2;
                            if (lookahead < cmdLine.Length && cmdLine[lookahead] == '"')
                            {
                                current.Append('\\');
                                i++;
                                continue;
                            }
                        }
                    }

                    if (c == '"')
                    {
                        inQuotes = false;
                        continue;
                    }

                    current.Append(c);
                }
                else
                {
                    if (char.IsWhiteSpace(c))
                    {
                        if (hasToken)
                        {
                            args.Add(current.ToString());
                            current.Clear();
                            hasToken = false;
                        }
                        continue;
                    }

                    hasToken = true;
                    if (c == '"')
                    {
                        inQuotes = true;
                        continue;
                    }

                    if (c == '\\' && i + 1 < cmdLine.Length && cmdLine[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                        continue;
                    }

                    current.Append(c);
                }
            }

            if (hasToken)
                args.Add(current.ToString());

            return args;
        }

        /// <summary>
        /// Appends entries to a WSLENV value without duplicating existing variable names.
        /// </summary>
        public static string BuildWslEnvValue(string existing, params string[] entries)
        {
            var result = new List<string>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddEntry(string raw)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    return;

                var entry = raw.Trim();
                var slashIdx = entry.IndexOf('/');
                var varName = slashIdx >= 0 ? entry[..slashIdx] : entry;
                if (string.IsNullOrEmpty(varName) || !seenNames.Add(varName))
                    return;

                result.Add(entry);
            }

            if (!string.IsNullOrEmpty(existing))
            {
                foreach (var part in existing.Split(':', StringSplitOptions.RemoveEmptyEntries))
                    AddEntry(part);
            }

            if (entries != null)
            {
                foreach (var entry in entries)
                    AddEntry(entry);
            }

            return string.Join(':', result);
        }

        /// <summary>
        /// Builds the argument list for `wsl.exe [-d &lt;distro&gt;] [--cd &lt;linuxWorkDir&gt;] --exec [env PATH=&lt;linuxEnvPath&gt;] &lt;linuxGitPath&gt; &lt;gitArgs...&gt;`.
        /// </summary>
        public static List<string> BuildWslProcessArgs(string distro, string linuxWorkDir, string linuxGitPath, IEnumerable<string> gitArgs, string linuxEnvPath = null)
        {
            var argv = new List<string>();
            if (!string.IsNullOrWhiteSpace(distro))
            {
                argv.Add("-d");
                argv.Add(distro);
            }

            if (!string.IsNullOrWhiteSpace(linuxWorkDir))
            {
                argv.Add("--cd");
                argv.Add(linuxWorkDir);
            }

            argv.Add("--exec");
            if (!string.IsNullOrWhiteSpace(linuxEnvPath))
            {
                argv.Add("env");
                argv.Add($"PATH={linuxEnvPath}");
            }

            argv.Add(string.IsNullOrWhiteSpace(linuxGitPath) ? "git" : linuxGitPath);

            if (gitArgs != null)
                argv.AddRange(gitArgs);

            return argv;
        }

        /// <summary>
        /// Wraps a Windows diff/merge tool command template so that Linux paths passed by WSL git
        /// in $LOCAL, $REMOTE, $BASE, and $MERGED are converted to Windows paths via `wslpath -w`.
        /// </summary>
        public static string BuildExternalToolWslCmd(string wslExecPath, string cmdTemplate)
        {
            var prefix = """
                [ -n "$LOCAL" ] && LOCAL=$(wslpath -w "$LOCAL"); [ -n "$REMOTE" ] && REMOTE=$(wslpath -w "$REMOTE"); [ -n "$BASE" ] && BASE=$(wslpath -w "$BASE"); [ -n "$MERGED" ] && MERGED=$(wslpath -w "$MERGED");
                """.Trim();
            return $"{prefix} {wslExecPath.Quoted()} {cmdTemplate}";
        }

        /// <summary>
        /// Escapes a string as a POSIX single-quoted literal for shell scripts invoked via `sh -c`.
        /// </summary>
        public static string ShellQuote(string value)
        {
            if (value == null)
                return "''";

            return "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
        }

        /// <summary>
        /// Determines whether a clone/submodule argument refers to a local filesystem path rather than a remote URL.
        /// </summary>
        public static bool IsLocalFilePath(string urlOrPath)
        {
            if (string.IsNullOrWhiteSpace(urlOrPath))
                return false;

            if (IsWSLPath(urlOrPath))
                return true;

            if (urlOrPath.Length >= 2 && char.IsAsciiLetter(urlOrPath[0]) && urlOrPath[1] == ':')
                return true;

            return false;
        }

        private static bool ExtractGitSubcommand(string args, out string subcommand, out string nextArg)
        {
            subcommand = null;
            nextArg = null;
            if (string.IsNullOrWhiteSpace(args))
                return false;

            var tokens = SplitCommandLineArgs(args);
            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (token == "-c" || token == "-C" || token == "--git-dir" || token == "--work-tree" ||
                    token == "--namespace" || token == "--super-prefix" || token == "--config-env" || token == "--exec-path")
                {
                    i++;
                    continue;
                }

                if (token.StartsWith('-'))
                    continue;

                subcommand = token;
                if (i + 1 < tokens.Count)
                    nextArg = tokens[i + 1];
                return true;
            }

            return false;
        }

        /// <summary>
        /// Determines whether a git command argument string may contact a remote (requiring SSH agent / credential helper).
        /// Skipping auth probes for local commands (status, log, diff, commit, etc.) prevents unnecessary WSL process churn.
        /// </summary>
        public static bool IsRemoteGitCommand(string args)
        {
            if (!ExtractGitSubcommand(args, out var token, out var nextArg))
                return false;

            if (token.Equals("fetch", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("pull", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("push", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("clone", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("ls-remote", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("submodule", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("lfs", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("send-email", StringComparison.OrdinalIgnoreCase))
                return true;

            if (token.Equals("remote", StringComparison.OrdinalIgnoreCase) &&
                nextArg != null &&
                nextArg.Equals("update", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        /// <summary>
        /// Determines whether a git command argument string can invoke client-side hooks (e.g. Husky, pre-commit, lefthook)
        /// that may rely on tools added to PATH in WSL shell profiles (`nvm`, `fnm`, `volta`, `mise`, `asdf`, `~/.local/bin`).
        /// </summary>
        public static bool MayRunGitHooks(string args)
        {
            if (!ExtractGitSubcommand(args, out var token, out _))
                return false;

            return token.Equals("commit", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("push", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("pull", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("merge", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("rebase", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("cherry-pick", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("revert", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("checkout", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("switch", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("worktree", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("clone", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("am", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("gc", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("maintenance", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("send-email", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("flow", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("submodule", StringComparison.OrdinalIgnoreCase) ||
                   token.Equals("lfs", StringComparison.OrdinalIgnoreCase);
        }

        private const string ShellPathMarkerStart = "__SG_PATH_START__";
        private const string ShellPathMarkerEnd = "__SG_PATH_END__";

        /// <summary>
        /// Builds a portable shell snippet that resolves the user's login (and optionally interactive) shell PATH,
        /// wrapped in sentinel markers so banners/MOTD text cannot corrupt the result.
        /// </summary>
        public static string BuildShellPathProbeScript(bool interactive)
        {
            var flags = interactive ? "-lic" : "-lc";
            return
                "s=\"${SHELL:-/bin/sh}\"; " +
                "[ -x \"$s\" ] || s=/bin/sh; " +
                "case \"$s\" in " +
                $"*/fish) TERM=dumb \"$s\" {flags} 'printf \"\\n{ShellPathMarkerStart}%s{ShellPathMarkerEnd}\\n\" (string join : $PATH)' </dev/null 2>/dev/null ;; " +
                $"*) TERM=dumb \"$s\" {flags} 'printf \"\\n{ShellPathMarkerStart}%s{ShellPathMarkerEnd}\\n\" \"$PATH\"' </dev/null 2>/dev/null ;; " +
                "esac";
        }

        /// <summary>
        /// Extracts and validates the PATH emitted by <see cref="BuildShellPathProbeScript"/>.
        /// </summary>
        public static string ParseShellPathProbeOutput(string output)
        {
            if (string.IsNullOrEmpty(output))
                return null;

            var startIdx = output.LastIndexOf(ShellPathMarkerStart, StringComparison.Ordinal);
            if (startIdx < 0)
                return null;

            var valueStart = startIdx + ShellPathMarkerStart.Length;
            var endIdx = output.IndexOf(ShellPathMarkerEnd, valueStart, StringComparison.Ordinal);
            if (endIdx < 0)
                return null;

            var path = output[valueStart..endIdx].Trim('\r', '\n');
            if (string.IsNullOrWhiteSpace(path) || !path.Contains('/'))
                return null;

            if (path.IndexOfAny(['\0', '\r', '\n']) >= 0)
                return null;

            return path;
        }

        /// <summary>
        /// Parses the output of `wsl.exe -l -q` (UTF-16LE decoded) into clean distro names.
        /// </summary>
        public static List<string> ParseDistroListOutput(string output)
        {
            var distros = new List<string>();
            if (string.IsNullOrWhiteSpace(output))
                return distros;

            var cleaned = output.Replace("\0", string.Empty).TrimStart('\uFEFF');
            var lines = cleaned.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                line = REG_DEFAULT_MARKER().Replace(line, string.Empty).Trim();
                if (line.StartsWith("* ", StringComparison.Ordinal))
                    line = line[2..].Trim();

                if (!string.IsNullOrWhiteSpace(line))
                    distros.Add(line);
            }

            return distros;
        }

        /// <summary>
        /// Cleans NUL bytes / UTF-16LE artifacts that `wsl.exe` itself emits on host-level failures.
        /// </summary>
        public static string DecodeWslErrorOutput(string output)
        {
            if (string.IsNullOrEmpty(output))
                return string.Empty;

            if (!output.Contains('\0'))
                return output;

            return output.Replace("\0", string.Empty).TrimStart('\uFEFF');
        }

        /// <summary>
        /// Validates and trims the output of the WSL SSH_AUTH_SOCK probe.
        /// </summary>
        public static string ParseSshAuthSockProbeOutput(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return null;

            var trimmed = output.Trim();
            var lastLine = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            if (string.IsNullOrEmpty(lastLine) || !lastLine.StartsWith('/'))
                return null;

            return lastLine;
        }

        /// <summary>
        /// Builds a portable POSIX sh script that finds git repositories (`.git` dirs/files and bare repos) inside Linux without 9P overhead.
        /// Emits one path per line prefixed with `REPO:` (normal repo) or `BARE:` (bare repo).
        /// </summary>
        public static string BuildScanReposScript(string linuxRoot, int maxDepth = 6)
        {
            var qRoot = ShellQuote(linuxRoot);
            return
                $"root={qRoot}; " +
                $"[ -d \"$root\" ] || exit 1; " +
                $"find \"$root\" -mindepth 1 -maxdepth {maxDepth} \\( -name node_modules -o \\( -name '.*' ! -name '.git' \\) \\) -prune -o " +
                $"-name '.git' -prune -exec sh -c 'for g; do printf \"REPO:%s\\n\" \"$(dirname \"$g\")\"; done' _ {{}} + 2>/dev/null; " +
                $"find \"$root\" -mindepth 1 -maxdepth {maxDepth} \\( -name node_modules -o -name '.*' \\) -prune -o " +
                $"-type d -name 'refs' -exec sh -c 'for r; do d=$(dirname \"$r\"); [ \"$(basename \"$d\")\" != \".git\" ] && [ -f \"$d/HEAD\" ] && [ -d \"$d/objects\" ] && printf \"BARE:%s\\n\" \"$d\"; done' _ {{}} + 2>/dev/null";
        }

        /// <summary>
        /// Builds a self-terminating POSIX sh watcher script for a WSL repository.
        /// Uses `inotifywait` for instant real-time events when available (otherwise a lightweight polling loop),
        /// and monitors stdin EOF via a POSIX `read` watchdog on fd 3 so closing the tab, exiting SourceGit,
        /// or even crashing kills `inotifywait`/polling children inside WSL2 with zero orphans.
        /// </summary>
        public static string BuildWatcherScript(string linuxRoot, string linuxGitDir)
        {
            var qRoot = ShellQuote(linuxRoot);
            var qGitDir = ShellQuote(linuxGitDir);

            return
                $"root={qRoot}; gitdir={qGitDir}; child=''; guard=''; " +
                "cleanup() { " +
                "  trap - EXIT INT TERM HUP; " +
                "  [ -n \"$guard\" ] && kill -TERM \"$guard\" 2>/dev/null; " +
                "  [ -n \"$child\" ] && kill -TERM \"$child\" 2>/dev/null; " +
                "}; " +
                "trap 'cleanup; exit 0' INT TERM HUP; " +
                "trap 'cleanup' EXIT; " +
                "exec 3<&0; " +
                "( " +
                "  exec 3<&-; " +
                "  if command -v inotifywait >/dev/null 2>&1; then " +
                "    if [ \"$root/.git\" = \"$gitdir\" ]; then " +
                "      exec inotifywait -m -r -q -e close_write,create,delete,move --exclude '/\\.git/(objects|lfs|fsmonitor--daemon)/' --format 'PATH:%w%f' \"$root\"; " +
                "    else " +
                "      exec inotifywait -m -r -q -e close_write,create,delete,move --exclude '/(objects|lfs|fsmonitor--daemon)/' --format 'PATH:%w%f' \"$root\" \"$gitdir\"; " +
                "    fi; " +
                "  else " +
                "    sp=''; " +
                "    trap '[ -n \"$sp\" ] && kill -TERM \"$sp\" 2>/dev/null; exit 0' INT TERM HUP; " +
                "    prev_git=''; prev_wc=''; " +
                "    while [ -d \"$root\" ]; do " +
                "      cur_git=$( ( (stat -c '%n:%Y:%s:%i' \"$gitdir/HEAD\" \"$gitdir/index\" \"$gitdir/packed-refs\" \"$gitdir/MERGE_HEAD\" \"$gitdir/AUTO_MERGE\" \"$gitdir/BISECT_START\" \"$gitdir/logs/refs/stash\" 2>/dev/null || ls -ln \"$gitdir/HEAD\" \"$gitdir/index\" \"$gitdir/packed-refs\" \"$gitdir/MERGE_HEAD\" \"$gitdir/AUTO_MERGE\" \"$gitdir/BISECT_START\" \"$gitdir/logs/refs/stash\" 2>/dev/null); " +
                "        find \"$gitdir/refs\" \"$gitdir/reftable\" \"$gitdir/worktrees\" \"$gitdir/modules\" -maxdepth 3 \\( -name HEAD -o -name ORIG_HEAD -o -type f \\) -exec sh -c 'stat -c \"%n:%Y:%s:%i\" \"$@\" 2>/dev/null || ls -ln \"$@\" 2>/dev/null' _ {{}} + 2>/dev/null | sort) | cksum); " +
                "      cur_wc=$(git -C \"$root\" --no-optional-locks status --porcelain=v1 -uall 2>/dev/null | cksum); " +
                "      if [ -n \"$prev_git\" ] && [ \"$cur_git\" != \"$prev_git\" ]; then printf 'POLL:GIT\\n'; fi; " +
                "      if [ -n \"$prev_wc\" ] && [ \"$cur_wc\" != \"$prev_wc\" ]; then printf 'POLL:WC\\n'; fi; " +
                "      prev_git=\"$cur_git\"; prev_wc=\"$cur_wc\"; " +
                "      sleep 2 & sp=$!; wait \"$sp\" 2>/dev/null; sp=''; " +
                "    done; " +
                "  fi " +
                ") & " +
                "child=$!; " +
                "( " +
                "  trap 'exit 0' INT TERM HUP; " +
                "  while IFS= read -r _ <&3; do :; done; " +
                "  kill -TERM $$ 2>/dev/null " +
                ") & " +
                "guard=$!; " +
                "exec 3<&-; " +
                "wait \"$child\" 2>/dev/null";
        }

        /// <summary>
        /// List installed WSL distributions on Windows.
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static List<string> ListDistributions()
        {
            if (!IsAvailable)
                return [];

            var output = ExecuteCapture(null, ["-l", "-q"], Encoding.Unicode, out var exitCode, timeoutMs: 5000);
            if (exitCode != 0 || string.IsNullOrWhiteSpace(output))
                return [];

            return ParseDistroListOutput(output);
        }

        /// <summary>
        /// Reads and caches `[automount] root` from `/etc/wsl.conf` for the specified distro.
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static string GetMountRoot(string distro)
        {
            var key = string.IsNullOrWhiteSpace(distro) ? "__default__" : distro;
            if (_mountRootCache.TryGetValue(key, out var cached) &&
                (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                return cached.Value;

            if (!IsAvailable)
                return "/mnt/";

            lock (GetDistroLock("mount:" + key))
            {
                if (_mountRootCache.TryGetValue(key, out cached) &&
                    (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                    return cached.Value;

                var argv = BuildWslProcessArgs(distro, null, "cat", ["/etc/wsl.conf"]);
                var output = ExecuteCapture(null, argv, Encoding.UTF8, out var exitCode, timeoutMs: 3000);
                var root = exitCode == 0 ? ParseAutomountRoot(output) : "/mnt/";
                // Cache successful reads permanently; cache missing /etc/wsl.conf (exit 1) for NegativeCacheTtl too.
                _mountRootCache[key] = new CachedProbe<string>(exitCode == 0 || exitCode == 1, root, DateTime.UtcNow);
                return root;
            }
        }

        /// <summary>
        /// Find git executable in the specified WSL distribution (cached, single-flight).
        /// Returns null if git is not installed in that distro.
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static string FindGitExecutable(string distro = null)
        {
            if (!IsAvailable)
                return null;

            var useDistro = string.IsNullOrWhiteSpace(distro) ? DefaultDistro : distro;
            var key = string.IsNullOrWhiteSpace(useDistro) ? "__default__" : useDistro;
            if (_gitPathCache.TryGetValue(key, out var cached) &&
                (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                return cached.Found ? cached.Value : null;

            lock (GetDistroLock("git:" + key))
            {
                if (_gitPathCache.TryGetValue(key, out cached) &&
                    (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                    return cached.Found ? cached.Value : null;

                var argv = BuildWslProcessArgs(useDistro, null, "sh", ["-c", "command -v git"]);
                var output = ExecuteCapture(null, argv, Encoding.UTF8, out var exitCode, timeoutMs: 5000);
                var path = exitCode == 0 ? output?.Trim() : null;
                if (!string.IsNullOrEmpty(path) && path.StartsWith('/'))
                {
                    _gitPathCache[key] = new CachedProbe<string>(true, path, DateTime.UtcNow);
                    return path;
                }

                _gitPathCache[key] = new CachedProbe<string>(false, null, DateTime.UtcNow);
                return null;
            }
        }

        /// <summary>
        /// Get git version from WSL.
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static string GetGitVersion(string distro = null, string gitPath = null)
        {
            if (!IsAvailable)
                return null;

            var useDistro = string.IsNullOrWhiteSpace(distro) ? DefaultDistro : distro;
            var argv = BuildWslProcessArgs(useDistro, null, gitPath ?? "git", ["--version"]);
            var output = ExecuteCapture(null, argv, Encoding.UTF8, out var exitCode, timeoutMs: 5000);
            return exitCode == 0 && !string.IsNullOrWhiteSpace(output) ? output.Trim() : null;
        }

        /// <summary>
        /// Get git-flow version output from WSL.
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static string GetGitFlowVersion(string distro = null, string gitPath = null)
        {
            if (!IsAvailable)
                return null;

            var useDistro = string.IsNullOrWhiteSpace(distro) ? DefaultDistro : distro;
            var argv = BuildWslProcessArgs(useDistro, null, gitPath ?? "git", ["flow", "version"]);
            var output = ExecuteCapture(null, argv, Encoding.UTF8, out var exitCode, timeoutMs: 5000);
            return exitCode == 0 && !string.IsNullOrWhiteSpace(output) ? output.Trim() : null;
        }

        /// <summary>
        /// Probes once (cached, single-flight) for a live SSH_AUTH_SOCK inside the WSL distro.
        /// Checks inherited env and standard socket paths first (non-interactive, fast),
        /// then falls back to a short-timeout interactive shell probe with stdin closed.
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static string GetSshAuthSock(string distro)
        {
            if (!IsAvailable)
                return null;

            var useDistro = string.IsNullOrWhiteSpace(distro) ? DefaultDistro : distro;
            var key = string.IsNullOrWhiteSpace(useDistro) ? "__default__" : useDistro;
            if (_sshAuthSockCache.TryGetValue(key, out var cached) &&
                (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                return cached.Found ? cached.Value : null;

            lock (GetDistroLock("ssh:" + key))
            {
                if (_sshAuthSockCache.TryGetValue(key, out cached) &&
                    (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                    return cached.Found ? cached.Value : null;

                // Fast non-interactive check first (avoids running oh-my-zsh/nvm/conda/etc.).
                const string fastProbe =
                    "if [ -n \"$SSH_AUTH_SOCK\" ] && [ -S \"$SSH_AUTH_SOCK\" ]; then printf '%s\\n' \"$SSH_AUTH_SOCK\"; exit 0; fi; " +
                    "uid=$(id -u); " +
                    "for c in \"${XDG_RUNTIME_DIR:-/run/user/$uid}/ssh-agent.socket\" \"/run/user/$uid/keyring/ssh\" \"/run/user/$uid/gnupg/S.gpg-agent.ssh\"; do " +
                    "  if [ -S \"$c\" ]; then printf '%s\\n' \"$c\"; exit 0; fi; " +
                    "done; exit 1";

                var fastArgv = BuildWslProcessArgs(useDistro, null, "sh", ["-c", fastProbe]);
                var fastOutput = ExecuteCapture(null, fastArgv, Encoding.UTF8, out var fastExit, timeoutMs: 2500);
                var sock = fastExit == 0 ? ParseSshAuthSockProbeOutput(fastOutput) : null;

                if (sock == null)
                {
                    const string rcProbe =
                        "s=$(TERM=dumb ${SHELL:-/bin/sh} -ic 'printf %s \"$SSH_AUTH_SOCK\"' </dev/null 2>/dev/null); " +
                        "if [ -n \"$s\" ] && [ -S \"$s\" ]; then printf '%s\\n' \"$s\"; exit 0; fi; exit 1";

                    var rcArgv = BuildWslProcessArgs(useDistro, null, "sh", ["-c", rcProbe]);
                    var rcOutput = ExecuteCapture(null, rcArgv, Encoding.UTF8, out var rcExit, timeoutMs: 2000);
                    sock = rcExit == 0 ? ParseSshAuthSockProbeOutput(rcOutput) : null;
                }

                _sshAuthSockCache[key] = new CachedProbe<string>(sock != null, sock, DateTime.UtcNow);
                return sock;
            }
        }

        /// <summary>
        /// Probes once (cached, single-flight) for the WSL user's login/interactive shell PATH
        /// so client-side git hooks can find tools configured in shell profiles (`nvm`, `fnm`, `volta`, `mise`, `asdf`, etc.).
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static string GetShellPath(string distro)
        {
            if (!IsAvailable)
                return null;

            var useDistro = string.IsNullOrWhiteSpace(distro) ? DefaultDistro : distro;
            var key = string.IsNullOrWhiteSpace(useDistro) ? "__default__" : useDistro;
            if (_shellPathCache.TryGetValue(key, out var cached) &&
                (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                return cached.Found ? cached.Value : null;

            lock (GetDistroLock("path:" + key))
            {
                if (_shellPathCache.TryGetValue(key, out cached) &&
                    (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                    return cached.Found ? cached.Value : null;

                // Try login+interactive (-lic) first so both ~/.profile and ~/.bashrc (~/.zshrc) are loaded (e.g. nvm/fnm/volta).
                // Parse markers regardless of exit code because user rc files can legitimately return non-zero on their last command.
                var interactiveArgv = BuildWslProcessArgs(useDistro, null, "sh", ["-c", BuildShellPathProbeScript(interactive: true)]);
                var interactiveOutput = ExecuteCapture(null, interactiveArgv, Encoding.UTF8, out _, timeoutMs: 4000);
                var resolvedPath = ParseShellPathProbeOutput(interactiveOutput);

                if (resolvedPath == null)
                {
                    // Fall back to login non-interactive (-lc) if interactive rc timed out or failed.
                    var loginArgv = BuildWslProcessArgs(useDistro, null, "sh", ["-c", BuildShellPathProbeScript(interactive: false)]);
                    var loginOutput = ExecuteCapture(null, loginArgv, Encoding.UTF8, out _, timeoutMs: 2500);
                    resolvedPath = ParseShellPathProbeOutput(loginOutput);
                }

                _shellPathCache[key] = new CachedProbe<string>(resolvedPath != null, resolvedPath, DateTime.UtcNow);
                return resolvedPath;
            }
        }

        /// <summary>
        /// Checks whether the WSL distro already has a `credential.helper` configured in git (cached, single-flight).
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static bool HasConfiguredCredentialHelper(string distro, string gitPath = null)
        {
            if (!IsAvailable)
                return false;

            var useDistro = string.IsNullOrWhiteSpace(distro) ? DefaultDistro : distro;
            var key = string.IsNullOrWhiteSpace(useDistro) ? "__default__" : useDistro;
            if (_credentialHelperCache.TryGetValue(key, out var cached) &&
                (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                return cached.Value;

            lock (GetDistroLock("cred:" + key))
            {
                if (_credentialHelperCache.TryGetValue(key, out cached) &&
                    (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                    return cached.Value;

                var argv = BuildWslProcessArgs(useDistro, null, gitPath ?? "git", ["config", "--get", "credential.helper"]);
                var output = ExecuteCapture(null, argv, Encoding.UTF8, out var exitCode, timeoutMs: 3000);
                var hasHelper = exitCode == 0 && !string.IsNullOrWhiteSpace(output);
                _credentialHelperCache[key] = new CachedProbe<bool>(hasHelper, hasHelper, DateTime.UtcNow);
                return hasHelper;
            }
        }

        /// <summary>
        /// Attempts to locate Windows Git Credential Manager and return its WSL Linux path (cached, single-flight).
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static string FindWindowsGcmWslPath(string distro)
        {
            var key = string.IsNullOrWhiteSpace(distro) ? "__default__" : distro;
            if (_gcmPathCache.TryGetValue(key, out var cached) &&
                (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                return cached.Found ? cached.Value : null;

            lock (GetDistroLock("gcm:" + key))
            {
                if (_gcmPathCache.TryGetValue(key, out cached) &&
                    (cached.Found || DateTime.UtcNow - cached.CheckedAtUtc < NegativeCacheTtl))
                    return cached.Found ? cached.Value : null;

                var candidates = new List<string>();
                var hostGit = OS.FindGitExecutable();
                if (!string.IsNullOrEmpty(hostGit))
                {
                    var binDir = Path.GetDirectoryName(hostGit);
                    if (!string.IsNullOrEmpty(binDir))
                        candidates.Add(Path.GetFullPath(Path.Combine(binDir, "..", "mingw64", "bin", "git-credential-manager.exe")));
                }

                candidates.Add(@"C:\Program Files\Git\mingw64\bin\git-credential-manager.exe");

                foreach (var candidate in candidates)
                {
                    if (File.Exists(candidate))
                    {
                        var wslPath = ConvertWindowsPathToWSL(candidate, distro);
                        _gcmPathCache[key] = new CachedProbe<string>(true, wslPath, DateTime.UtcNow);
                        return wslPath;
                    }
                }

                _gcmPathCache[key] = new CachedProbe<string>(false, null, DateTime.UtcNow);
                return null;
            }
        }

        /// <summary>
        /// Scans a WSL directory for git repositories directly inside Linux via `find`.
        /// Returns null if the WSL scan failed so callers can fall back to standard traversal.
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static List<(string Path, bool IsBare)> ScanRepositories(string wslRootDir, int maxDepth = 6)
        {
            if (!IsAvailable || !TryParseWslPath(wslRootDir, out var distro, out var linuxRoot))
                return null;

            var script = BuildScanReposScript(linuxRoot, maxDepth);
            var argv = BuildWslProcessArgs(distro, null, "sh", ["-c", script]);
            var output = ExecuteCapture(null, argv, Encoding.UTF8, out var exitCode, timeoutMs: 30000);
            if (exitCode != 0)
                return null;

            var mountRoot = GetMountRoot(distro);
            var results = new List<(string Path, bool IsBare)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var lines = (output ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                bool isBare;
                string linuxPath;
                if (line.StartsWith("REPO:", StringComparison.Ordinal))
                {
                    isBare = false;
                    linuxPath = line[5..].Trim();
                }
                else if (line.StartsWith("BARE:", StringComparison.Ordinal))
                {
                    isBare = true;
                    linuxPath = line[5..].Trim();
                }
                else
                {
                    continue;
                }

                if (string.IsNullOrEmpty(linuxPath))
                    continue;

                var winPath = ConvertWSLPathToWindows(linuxPath, distro, mountRoot).Replace('\\', '/').TrimEnd('/');
                if (seen.Add(winPath))
                    results.Add((winPath, isBare));
            }

            return results;
        }

        [SupportedOSPlatform("windows")]
        private static bool CheckWSLAvailability()
        {
            try
            {
                ExecuteCapture(null, ["--status"], Encoding.Unicode, out var exitCode, timeoutMs: 5000);
                return exitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        [SupportedOSPlatform("windows")]
        private static string GetDefaultDistribution()
        {
            var distros = ListDistributions();
            return distros.Count > 0 ? distros[0] : null;
        }

        [SupportedOSPlatform("windows")]
        private static string ExecuteCapture(string distro, IEnumerable<string> args, Encoding stdoutEncoding, out int exitCode, int timeoutMs)
        {
            exitCode = -1;
            var start = new ProcessStartInfo
            {
                FileName = "wsl.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = stdoutEncoding ?? Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            if (!string.IsNullOrWhiteSpace(distro))
            {
                start.ArgumentList.Add("-d");
                start.ArgumentList.Add(distro);
            }

            foreach (var arg in args)
                start.ArgumentList.Add(arg);

            try
            {
                using var proc = Process.Start(start);
                if (proc == null)
                    return null;

                using var tracking = TrackProcess(proc, null, closeStdInOnStop: false);

                // Close stdin immediately so interactive shells or prompts cannot hang waiting for input.
                try { proc.StandardInput.Close(); } catch { }

                // Drain stderr concurrently to avoid classic pipe-buffer deadlocks.
                var outputTask = proc.StandardOutput.ReadToEndAsync();
                var errorTask = proc.StandardError.ReadToEndAsync();

                if (!proc.WaitForExit(timeoutMs))
                {
                    try { proc.Kill(true); } catch { }
                    return null;
                }

                exitCode = proc.ExitCode;

                // Bound stream drain wait in case a grandchild inherited stdout/stderr handles.
                if (System.Threading.Tasks.Task.WhenAll(outputTask, errorTask).Wait(500))
                    return outputTask.Result;

                return outputTask.IsCompletedSuccessfully ? outputTask.Result : null;
            }
            catch
            {
                return null;
            }
        }

        [GeneratedRegex(@"^[\*\s]*\(.*?\)[\*\s]*", RegexOptions.IgnoreCase)]
        private static partial Regex REG_DEFAULT_MARKER();

        [GeneratedRegex(@"^//(?:wsl\$|wsl\.localhost)/([^/]+)(?:/(.*))?$", RegexOptions.IgnoreCase)]
        private static partial Regex REG_WSL_PATH();
    }
}
