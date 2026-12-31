using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SourceGit.Commands
{
    public partial class Command
    {
        public class Result
        {
            public bool IsSuccess { get; set; } = false;
            public string StdOut { get; set; } = string.Empty;
            public string StdErr { get; set; } = string.Empty;

            public static Result Failed(string reason) => new Result() { StdErr = reason };
        }

        public enum EditorType
        {
            None,
            CoreEditor,
            RebaseEditor,
        }

        public string Context { get; set; } = string.Empty;
        public string WorkingDirectory { get; set; } = null;
        public EditorType Editor { get; set; } = EditorType.CoreEditor;
        public string SSHKey { get; set; } = string.Empty;
        public string Args { get; set; } = string.Empty;
        public ViewModels.Repository Repository { get; set; } = null;

        // Only used in `ExecAsync` mode.
        public CancellationToken CancellationToken { get; set; } = CancellationToken.None;
        public bool RaiseError { get; set; } = true;
        public Models.ICommandLog Log { get; set; } = null;

        public async Task<bool> ExecAsync()
        {
            Log?.AppendLine($"$ git {Args}\n");

            var errs = new List<string>();

            using var proc = new Process();
            var captured = new CapturedProcess();
            var capturedLock = new object();

            // Not safe, please only use `CancellationToken` in readonly commands.
            using var registration = CancellationToken.CanBeCanceled
                ? CancellationToken.Register(() =>
                {
                    lock (capturedLock)
                    {
                        try
                        {
                            if (captured is { Process: { HasExited: false } })
                                Native.OS.TerminateProcess(captured.Process);
                        }
                        catch
                        {
                            // Ignore errors when trying to terminate the process.
                        }
                    }
                })
                : default;

            Native.WSL.TrackedWslProcess wslTracking = null;
            try
            {
                await Task.Run(() =>
                {
                    var startInfo = CreateGitStartInfo(true);
                    startInfo.RedirectStandardInput = true;
                    proc.StartInfo = startInfo;
                    proc.OutputDataReceived += (_, e) => HandleOutput(Native.WSL.DecodeWslErrorOutput(e.Data), errs);
                    proc.ErrorDataReceived += (_, e) => HandleOutput(Native.WSL.DecodeWslErrorOutput(e.Data), errs);

                    CancellationToken.ThrowIfCancellationRequested();

                    proc.Start();
                    try { proc.StandardInput.Close(); } catch { }

                    if (string.Equals(startInfo.FileName, "wsl.exe", StringComparison.OrdinalIgnoreCase))
                        wslTracking = Native.WSL.TrackProcess(proc, WorkingDirectory, closeStdInOnStop: false);

                    lock (capturedLock)
                    {
                        captured.Process = proc;
                        if (CancellationToken.IsCancellationRequested)
                        {
                            try
                            {
                                if (!proc.HasExited)
                                    Native.OS.TerminateProcess(proc);
                            }
                            catch
                            {
                                // Ignore errors when trying to terminate the process.
                            }

                            CancellationToken.ThrowIfCancellationRequested();
                        }
                    }

                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                }, CancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (capturedLock)
                {
                    captured.Process = null;
                }

                wslTracking?.Dispose();
                Log?.AppendLine(string.Empty);
                return false;
            }
            catch (Exception e)
            {
                lock (capturedLock)
                {
                    captured.Process = null;
                }

                wslTracking?.Dispose();
                if (RaiseError)
                    RaiseException(e.Message);

                Log?.AppendLine(string.Empty);
                return false;
            }

            try
            {
                await proc.WaitForExitAsync(CancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                HandleOutput(e.Message, errs);
            }
            finally
            {
                lock (capturedLock)
                {
                    captured.Process = null;
                }

                wslTracking?.Dispose();
            }

            Log?.AppendLine(string.Empty);

            if (!CancellationToken.IsCancellationRequested && proc.ExitCode != 0)
            {
                if (RaiseError)
                {
                    string joinedErrs;
                    lock (errs)
                    {
                        joinedErrs = string.Join("\n", errs);
                    }

                    var errMsg = Native.WSL.DecodeWslErrorOutput(joinedErrs).Trim();
                    if (!string.IsNullOrEmpty(errMsg))
                        RaiseException(errMsg);
                }

                return false;
            }

            return true;
        }

        /// <summary>
        /// Creates a ProcessStartInfo for direct git invocations (e.g. binary stdout/stdin streaming)
        /// using the same location-first WSL/host git resolution as Command.
        /// </summary>
        public static ProcessStartInfo CreateRawGitStartInfo(
            string workingDirectory,
            string args,
            bool redirectInput = false,
            bool redirectOutput = true,
            bool redirectError = true,
            string repoOverride = null)
        {
            var target = Native.OS.ResolveGitTarget(workingDirectory, repoOverride);
            var start = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = redirectInput,
                RedirectStandardOutput = redirectOutput,
                RedirectStandardError = redirectError,
            };

            if (target.UseWsl && OperatingSystem.IsWindows())
            {
                var linuxCwd = string.IsNullOrEmpty(workingDirectory)
                    ? null
                    : Native.WSL.ConvertWindowsPathToWSL(workingDirectory, target.Distro);
                var parsedArgs = Native.WSL.SplitCommandLineArgs(args);
                var argv = Native.WSL.BuildWslProcessArgs(target.Distro, linuxCwd, target.GitPath, parsedArgs);

                start.FileName = "wsl.exe";
                foreach (var a in argv)
                    start.ArgumentList.Add(a);

                start.Environment["LANG"] = "C";
                start.Environment["LC_ALL"] = "C";
                start.Environment["SOURCEGIT_WSL_DISTRO"] = target.Distro ?? string.Empty;
                start.Environment["WSLENV"] = Native.WSL.BuildWslEnvValue(
                    start.Environment.TryGetValue("WSLENV", out var existing) ? existing : Environment.GetEnvironmentVariable("WSLENV"),
                    "LANG",
                    "LC_ALL",
                    "SOURCEGIT_WSL_DISTRO");
            }
            else
            {
                start.FileName = target.GitPath;
                start.Arguments = args;
                if (!string.IsNullOrEmpty(workingDirectory))
                    start.WorkingDirectory = workingDirectory;

                if (!OperatingSystem.IsWindows())
                {
                    start.Environment["LANG"] = "C";
                    start.Environment["LC_ALL"] = "C";
                }
            }

            return start;
        }

        protected Native.OS.GitTarget ResolveTarget()
        {
            return Native.OS.ResolveGitTarget(WorkingDirectory, Repository?.Settings?.GitExecutableOverride);
        }

        protected bool IsUsingWslForCommand()
        {
            var target = ResolveTarget();
            return target.UseWsl && OperatingSystem.IsWindows();
        }

        protected string ToGitPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            var target = ResolveTarget();
            if (target.UseWsl && OperatingSystem.IsWindows())
                return Native.WSL.ConvertWindowsPathToWSL(path, target.Distro);

            return path;
        }

        protected string FromGitPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            var target = ResolveTarget();
            if (target.UseWsl && OperatingSystem.IsWindows())
                return Native.WSL.ConvertWSLPathToWindows(path, target.Distro);

            return path;
        }

        protected Result ReadToEnd()
        {
            using var proc = new Process();
            var startInfo = CreateGitStartInfo(true);
            startInfo.RedirectStandardInput = true;
            proc.StartInfo = startInfo;

            try
            {
                proc.Start();
                try { proc.StandardInput.Close(); } catch { }
            }
            catch (Exception e)
            {
                return Result.Failed(e.Message);
            }

            using var wslTracking = string.Equals(startInfo.FileName, "wsl.exe", StringComparison.OrdinalIgnoreCase)
                ? Native.WSL.TrackProcess(proc, WorkingDirectory, closeStdInOnStop: false)
                : null;

            var stdOutTask = proc.StandardOutput.ReadToEndAsync();
            var stdErrTask = proc.StandardError.ReadToEndAsync();
            Task.WhenAll(stdOutTask, stdErrTask).GetAwaiter().GetResult();
            proc.WaitForExit();

            return new Result
            {
                IsSuccess = proc.ExitCode == 0,
                StdOut = stdOutTask.Result,
                StdErr = Native.WSL.DecodeWslErrorOutput(stdErrTask.Result),
            };
        }

        protected async Task<Result> ReadToEndAsync()
        {
            using var proc = new Process();
            Native.WSL.TrackedWslProcess wslTracking = null;

            try
            {
                await Task.Run(() =>
                {
                    var startInfo = CreateGitStartInfo(true);
                    startInfo.RedirectStandardInput = true;
                    proc.StartInfo = startInfo;
                    CancellationToken.ThrowIfCancellationRequested();
                    proc.Start();
                    try { proc.StandardInput.Close(); } catch { }

                    if (string.Equals(startInfo.FileName, "wsl.exe", StringComparison.OrdinalIgnoreCase))
                        wslTracking = Native.WSL.TrackProcess(proc, WorkingDirectory, closeStdInOnStop: false);
                }, CancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                wslTracking?.Dispose();
                return Result.Failed(e.Message);
            }

            try
            {
                var stdOutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken);
                var stdErrTask = proc.StandardError.ReadToEndAsync(CancellationToken);
                var waitForExitTask = proc.WaitForExitAsync(CancellationToken);

                await Task.WhenAll(stdOutTask, stdErrTask, waitForExitTask).ConfigureAwait(false);

                return new Result
                {
                    IsSuccess = proc.ExitCode == 0,
                    StdOut = await stdOutTask.ConfigureAwait(false),
                    StdErr = Native.WSL.DecodeWslErrorOutput(await stdErrTask.ConfigureAwait(false)),
                };
            }
            finally
            {
                wslTracking?.Dispose();
            }
        }

        protected ProcessStartInfo CreateGitStartInfo(bool redirect)
        {
            var target = ResolveTarget();
            var useWSL = target.UseWsl && OperatingSystem.IsWindows();
            var isRemote = useWSL && Native.WSL.IsRemoteGitCommand(Args);
            var mayRunHooks = useWSL && Native.WSL.MayRunGitHooks(Args);
            var useSetSid = !useWSL && CancellationToken.CanBeCanceled && Native.OS.SupportSetSid();
            var selfExecFile = Environment.ProcessPath;
            var builder = new StringBuilder(2048);

            if (useSetSid)
                builder.Append(target.GitPath.Quoted()).Append(' ');

            builder.Append("--no-pager -c core.quotepath=off ");

            if (useWSL && OperatingSystem.IsWindows())
            {
                // Preserve the distro's own configured credential.helper if present;
                // otherwise fall back to Windows Git Credential Manager when installed.
                // Only probe on remote commands so local operations (status/log/diff/commit) never stall.
                if (isRemote && !Native.WSL.HasConfiguredCredentialHelper(target.Distro, target.GitPath))
                {
                    var wslGcm = Native.WSL.FindWindowsGcmWslPath(target.Distro);
                    if (!string.IsNullOrEmpty(wslGcm))
                        builder.Append("-c credential.helper=").Append(Native.WSL.ShellQuote(wslGcm).Quoted()).Append(' ');
                }
            }
            else
            {
                builder.Append("-c credential.helper=").Append(Native.OS.CredentialHelper).Append(' ');
            }

            switch (Editor)
            {
                case EditorType.CoreEditor:
                    var coreEditor = useWSL ? Native.WSL.ConvertWindowsPathToWSL(selfExecFile, target.Distro) : selfExecFile;
                    builder.Append($"""-c core.editor="\"{coreEditor}\" --core-editor" """);
                    break;
                case EditorType.RebaseEditor:
                    var rebaseEditor = useWSL ? Native.WSL.ConvertWindowsPathToWSL(selfExecFile, target.Distro) : selfExecFile;
                    builder.Append($"""-c core.editor="\"{rebaseEditor}\" --rebase-message-editor" -c sequence.editor="\"{rebaseEditor}\" --rebase-todo-editor" -c rebase.abbreviateCommands=true """);
                    break;
                default:
                    builder.Append("-c core.editor=true ");
                    break;
            }

            builder.Append(Args);

            var start = new ProcessStartInfo();
            start.UseShellExecute = false;
            start.CreateNoWindow = true;

            if (redirect)
            {
                start.RedirectStandardOutput = true;
                start.RedirectStandardError = true;
                start.StandardOutputEncoding = Encoding.UTF8;
                start.StandardErrorEncoding = Encoding.UTF8;
            }

            if (useWSL && OperatingSystem.IsWindows())
            {
                var linuxWorkingDir = string.IsNullOrEmpty(WorkingDirectory)
                    ? null
                    : Native.WSL.ConvertWindowsPathToWSL(WorkingDirectory, target.Distro);
                var parsedArgs = Native.WSL.SplitCommandLineArgs(builder.ToString());
                var linuxEnvPath = mayRunHooks ? Native.WSL.GetShellPath(target.Distro) : null;
                var argv = Native.WSL.BuildWslProcessArgs(target.Distro, linuxWorkingDir, target.GitPath, parsedArgs, linuxEnvPath);

                start.FileName = "wsl.exe";
                foreach (var a in argv)
                    start.ArgumentList.Add(a);

                var wslEnvEntries = new List<string>
                {
                    "SSH_ASKPASS_REQUIRE",
                    "SOURCEGIT_LAUNCH_AS_ASKPASS",
                    "SOURCEGIT_WSL_DISTRO",
                    "LANG",
                    "LC_ALL",
                };

                // Use WSLENV /p translation for SSH_ASKPASS so custom automount roots are honored.
                if (!string.IsNullOrEmpty(selfExecFile))
                {
                    start.Environment["SSH_ASKPASS"] = selfExecFile;
                    wslEnvEntries.Insert(0, "SSH_ASKPASS/p");
                }
                start.Environment["SSH_ASKPASS_REQUIRE"] = "prefer";
                start.Environment["SOURCEGIT_LAUNCH_AS_ASKPASS"] = "TRUE";
                start.Environment["SOURCEGIT_WSL_DISTRO"] = target.Distro ?? string.Empty;
                start.Environment["LANG"] = "C";
                start.Environment["LC_ALL"] = "C";

                if (!start.Environment.ContainsKey("GIT_SSH_COMMAND") && !string.IsNullOrEmpty(SSHKey))
                {
                    var sshKey = Native.WSL.ConvertWindowsPathToWSL(SSHKey, target.Distro);
                    start.Environment["GIT_SSH_COMMAND"] = $"ssh -i {Native.WSL.ShellQuote(sshKey)} -o AddKeysToAgent=yes";
                    wslEnvEntries.Add("GIT_SSH_COMMAND");
                }

                // Forward a live ssh-agent socket only for remote commands so local commands skip shell probing.
                if (isRemote)
                {
                    var sshAuthSock = Native.WSL.GetSshAuthSock(target.Distro);
                    if (!string.IsNullOrEmpty(sshAuthSock))
                    {
                        start.Environment["SSH_AUTH_SOCK"] = sshAuthSock;
                        wslEnvEntries.Add("SSH_AUTH_SOCK");
                    }
                }

                // Do NOT forward DISPLAY="required" into WSL: it would overwrite WSLg's DISPLAY=:0.
                start.Environment["WSLENV"] = Native.WSL.BuildWslEnvValue(
                    start.Environment.TryGetValue("WSLENV", out var existing) ? existing : Environment.GetEnvironmentVariable("WSLENV"),
                    wslEnvEntries.ToArray());
            }
            else
            {
                start.FileName = useSetSid ? Native.OS.GetSetSidExecutable() : target.GitPath;
                start.Arguments = builder.ToString();

                // Force using this app as SSH askpass program
                if (!string.IsNullOrEmpty(selfExecFile))
                    start.Environment["SSH_ASKPASS"] = selfExecFile; // Can not use parameter here, because it invoked by SSH with `exec`
                start.Environment["SSH_ASKPASS_REQUIRE"] = "prefer";
                start.Environment["SOURCEGIT_LAUNCH_AS_ASKPASS"] = "TRUE";
                if (!OperatingSystem.IsLinux())
                    start.Environment["DISPLAY"] = "required";

                // If an SSH private key was provided, sets the environment.
                if (!start.Environment.ContainsKey("GIT_SSH_COMMAND") && !string.IsNullOrEmpty(SSHKey))
                    start.Environment["GIT_SSH_COMMAND"] = $"ssh -i '{SSHKey}' -o AddKeysToAgent=yes";

                // Force the C locale on Unix, so that git's output (including fatal errors) can always be parsed.
                if (!OperatingSystem.IsWindows())
                {
                    start.Environment["LANG"] = "C";
                    start.Environment["LC_ALL"] = "C";
                }

                // Working directory
                if (!string.IsNullOrEmpty(WorkingDirectory))
                    start.WorkingDirectory = WorkingDirectory;
            }

            return start;
        }

        protected void RaiseException(string error)
        {
            Models.Notification.Send(Context, error, true);
        }

        private void HandleOutput(string line, List<string> errs)
        {
            if (line == null)
                return;

            Log?.AppendLine(line);

            // Lines to hide in error message.
            if (line.Length > 0)
            {
                if (line.StartsWith("remote: Enumerating objects:", StringComparison.Ordinal) ||
                    line.StartsWith("remote: Counting objects:", StringComparison.Ordinal) ||
                    line.StartsWith("remote: Compressing objects:", StringComparison.Ordinal) ||
                    line.StartsWith("Filtering content:", StringComparison.Ordinal) ||
                    line.StartsWith("hint:", StringComparison.Ordinal))
                    return;

                if (REG_PROGRESS().IsMatch(line))
                    return;
            }

            lock (errs)
            {
                errs.Add(line);
            }
        }

        private class CapturedProcess
        {
            public Process Process { get; set; } = null;
        }

        [GeneratedRegex(@"\d+%")]
        private static partial Regex REG_PROGRESS();
    }
}
