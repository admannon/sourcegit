using System;
using System.Diagnostics;
using System.IO;
using SourceGit.Models;
using SourceGit.Native;
using Xunit;

namespace SourceGit.Tests
{
    public class WSLTests
    {
        [Theory]
        [InlineData(@"\\wsl.localhost\Ubuntu\home\user\repo", "Ubuntu", "/home/user/repo")]
        [InlineData("//wsl.localhost/Ubuntu-24.04/home/user/my repo", "Ubuntu-24.04", "/home/user/my repo")]
        [InlineData(@"\\wsl$\Debian\srv\git\project", "Debian", "/srv/git/project")]
        [InlineData("//WSL$/Fedora/tmp/test", "Fedora", "/tmp/test")]
        [InlineData(@"\\wsl.localhost\Ubuntu", "Ubuntu", "/")]
        [InlineData("//wsl.localhost/Ubuntu/", "Ubuntu", "/")]
        public void TryParseWslPath_ValidPaths(string input, string expectedDistro, string expectedLinuxPath)
        {
            Assert.True(WSL.TryParseWslPath(input, out var distro, out var linuxPath));
            Assert.Equal(expectedDistro, distro);
            Assert.Equal(expectedLinuxPath, linuxPath);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(@"C:\Users\dev\repo")]
        [InlineData("/home/dev/repo")]
        [InlineData(@"\\server\share\repo")]
        public void TryParseWslPath_NonWslPaths(string input)
        {
            Assert.False(WSL.TryParseWslPath(input, out _, out _));
        }

        [Theory]
        [InlineData(@"\\wsl.localhost\Ubuntu\home\user\repo", "Ubuntu", "/mnt/", "/home/user/repo")]
        [InlineData("//wsl$/Debian/home/user/my repo", "Debian", "/mnt/", "/home/user/my repo")]
        [InlineData(@"C:\Users\dev\project", "Ubuntu", "/mnt/", "/mnt/c/Users/dev/project")]
        [InlineData(@"d:/code/my repo", "Ubuntu", "/mnt/", "/mnt/d/code/my repo")]
        [InlineData(@"C:\Users\dev\project", "Ubuntu", "/custom", "/custom/c/Users/dev/project")]
        [InlineData(@"C:\", "Ubuntu", "/mnt/", "/mnt/c/")]
        [InlineData("C:", "Ubuntu", "/mnt/", "/mnt/c")]
        [InlineData("/home/dev/already-linux", "Ubuntu", "/mnt/", "/home/dev/already-linux")]
        public void ConvertWindowsPathToWSL_Cases(string input, string distro, string mountRoot, string expected)
        {
            Assert.Equal(expected, WSL.ConvertWindowsPathToWSL(input, distro, mountRoot));
        }

        [Theory]
        [InlineData("/mnt/c/Users/dev/project", "Ubuntu", "/mnt/", @"C:\Users\dev\project")]
        [InlineData("/mnt/d", "Ubuntu", "/mnt/", @"D:\")]
        [InlineData("/mnt/foo/bar", "Ubuntu", "/mnt/", @"\\wsl.localhost\Ubuntu\mnt\foo\bar")]
        [InlineData("/custom/e/repo", "Ubuntu", "/custom/", @"E:\repo")]
        [InlineData("/home/user/repo", "Ubuntu-24.04", "/mnt/", @"\\wsl.localhost\Ubuntu-24.04\home\user\repo")]
        [InlineData("/", "Debian", "/mnt/", @"\\wsl.localhost\Debian")]
        [InlineData(@"\\wsl.localhost\Ubuntu\home\user\repo", "Debian", "/mnt/", @"\\wsl.localhost\Ubuntu\home\user\repo")]
        [InlineData(@"C:\already\windows", "Ubuntu", "/mnt/", @"C:\already\windows")]
        public void ConvertWSLPathToWindows_Cases(string input, string distro, string mountRoot, string expected)
        {
            Assert.Equal(expected, WSL.ConvertWSLPathToWindows(input, distro, mountRoot));
        }

        [Fact]
        public void TryParseWslGitSpec_And_Format()
        {
            Assert.True(WSL.TryParseWslGitSpec("wsl:Ubuntu-24.04:/usr/bin/git", out var distro, out var path));
            Assert.Equal("Ubuntu-24.04", distro);
            Assert.Equal("/usr/bin/git", path);
            Assert.Equal("wsl:Ubuntu-24.04:/usr/bin/git", WSL.FormatWslGitSpec(distro, path));

            Assert.True(WSL.TryParseWslGitSpec("wsl::/usr/local/bin/git", out distro, out path));
            Assert.Equal(string.Empty, distro);
            Assert.Equal("/usr/local/bin/git", path);

            Assert.True(WSL.TryParseWslGitSpec("wsl:Debian:", out distro, out path));
            Assert.Equal("Debian", distro);
            Assert.Equal("git", path);

            Assert.False(WSL.TryParseWslGitSpec(@"C:\Program Files\Git\bin\git.exe", out _, out _));
            Assert.False(WSL.TryParseWslGitSpec("/usr/bin/git", out _, out _));
        }

        [Fact]
        public void ParseAutomountRoot_ParsesIniSection()
        {
            var conf = """
                # Comment
                [boot]
                systemd=true

                [automount]
                enabled = true
                root = /windir
                """;
            Assert.Equal("/windir/", WSL.ParseAutomountRoot(conf));
            Assert.Equal("/mnt/", WSL.ParseAutomountRoot("[boot]\nsystemd=true\n"));
        }

        [Fact]
        public void SplitCommandLineArgs_PreservesSpecialCharsAndEscapedQuotes()
        {
            var cmd = """--no-pager -c core.editor="\"/mnt/c/Program Files/SourceGit.exe\" --core-editor" -c credential.helper="'/mnt/c/Program Files/Git/gcm.exe'" log --format="%H$%s" -- "src/my file (1).cs" "日本語.txt" """;
            var args = WSL.SplitCommandLineArgs(cmd);

            Assert.Equal("--no-pager", args[0]);
            Assert.Equal("-c", args[1]);
            Assert.Equal("""core.editor="/mnt/c/Program Files/SourceGit.exe" --core-editor""", args[2]);
            Assert.Equal("-c", args[3]);
            Assert.Equal("credential.helper='/mnt/c/Program Files/Git/gcm.exe'", args[4]);
            Assert.Equal("log", args[5]);
            Assert.Equal("--format=%H$%s", args[6]);
            Assert.Equal("--", args[7]);
            Assert.Equal("src/my file (1).cs", args[8]);
            Assert.Equal("日本語.txt", args[9]);
        }

        [Fact]
        public void BuildWslEnvValue_DeduplicatesIgnoringFlags()
        {
            var merged = WSL.BuildWslEnvValue(
                "EXISTING/u:SSH_ASKPASS/p",
                "SSH_ASKPASS/p",
                "SSH_ASKPASS_REQUIRE",
                "SOURCEGIT_WSL_DISTRO",
                "ssh_auth_sock");

            Assert.Equal("EXISTING/u:SSH_ASKPASS/p:SSH_ASKPASS_REQUIRE:SOURCEGIT_WSL_DISTRO:ssh_auth_sock", merged);
        }

        [Fact]
        public void BuildWslProcessArgs_BuildsExecInvocation()
        {
            var args = WSL.BuildWslProcessArgs("Ubuntu-24.04", "/home/user/my repo", "/usr/bin/git", ["status", "--short"]);
            Assert.Equal(
                ["-d", "Ubuntu-24.04", "--cd", "/home/user/my repo", "--exec", "/usr/bin/git", "status", "--short"],
                args);
        }

        [Fact]
        public void BuildExternalToolWslCmd_WrapsVarsWithWslPath()
        {
            var cmd = WSL.BuildExternalToolWslCmd("/mnt/c/Program Files/VSCode/Code.exe", "-n --wait --diff \"$LOCAL\" \"$REMOTE\"");
            Assert.Contains("LOCAL=$(wslpath -w \"$LOCAL\")", cmd);
            Assert.Contains("REMOTE=$(wslpath -w \"$REMOTE\")", cmd);
            Assert.Contains("\"/mnt/c/Program Files/VSCode/Code.exe\"", cmd);
        }

        [Fact]
        public void ParseDistroListOutput_CleansUtf16AndMarkers()
        {
            var raw = "\uFEFF*\0 \0(\0D\0e\0f\0a\0u\0l\0t\0)\0 \0U\0b\0u\0n\0t\0u\0\r\0\n\0D\0e\0b\0i\0a\0n\0\r\0\n\0";
            var list = WSL.ParseDistroListOutput(raw);
            Assert.Equal(["Ubuntu", "Debian"], list);
        }

        [Fact]
        public void DecodeWslErrorOutput_StripsNullBytesOnlyWhenPresent()
        {
            Assert.Equal("fatal: not a git repository", WSL.DecodeWslErrorOutput("fatal: not a git repository"));
            Assert.Equal("WSL error", WSL.DecodeWslErrorOutput("W\0S\0L\0 \0e\0r\0r\0o\0r\0"));
        }

        [Fact]
        public void IsLocalFilePath_DistinguishesUrlsFromPaths()
        {
            Assert.True(WSL.IsLocalFilePath(@"C:\repos\demo"));
            Assert.True(WSL.IsLocalFilePath(@"\\wsl.localhost\Ubuntu\home\dev\demo"));
            Assert.False(WSL.IsLocalFilePath("https://github.com/sourcegit-org/sourcegit.git"));
            Assert.False(WSL.IsLocalFilePath("git@github.com:sourcegit-org/sourcegit.git"));
            Assert.False(WSL.IsLocalFilePath("ssh://git@example.com/repo.git"));
        }

        [Fact]
        public void ParseSshAuthSockProbeOutput_ValidatesAbsoluteSocketPath()
        {
            Assert.Equal("/tmp/ssh-XYZ/agent.123", WSL.ParseSshAuthSockProbeOutput("welcome banner\n/tmp/ssh-XYZ/agent.123\n"));
            Assert.Null(WSL.ParseSshAuthSockProbeOutput("not-a-path"));
            Assert.Null(WSL.ParseSshAuthSockProbeOutput(""));
        }

        [Fact]
        public void BuildScanReposScript_FindsNormalAndBareReposWithPortableSh()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"sg-wsl-scan-{Guid.NewGuid():N}");
            try
            {
                var normalRepo = Path.Combine(tempRoot, "my group", "my's app");
                var bareRepo = Path.Combine(tempRoot, "bare.git");
                var ignoredRepo = Path.Combine(tempRoot, "node_modules", "pkg");
                Directory.CreateDirectory(Path.Combine(normalRepo, ".git"));
                Directory.CreateDirectory(Path.Combine(bareRepo, "refs"));
                Directory.CreateDirectory(Path.Combine(bareRepo, "objects"));
                File.WriteAllText(Path.Combine(bareRepo, "HEAD"), "ref: refs/heads/main\n");
                Directory.CreateDirectory(Path.Combine(ignoredRepo, ".git"));

                var script = WSL.BuildScanReposScript(tempRoot, maxDepth: 6);
                var start = new ProcessStartInfo("sh")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(script);

                using var proc = Process.Start(start)!;
                var stdout = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();

                Assert.Equal(0, proc.ExitCode);
                Assert.Contains($"REPO:{normalRepo}", stdout);
                Assert.Contains($"BARE:{bareRepo}", stdout);
                Assert.DoesNotContain(ignoredRepo, stdout);
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [Fact]
        public void BuildWatcherScript_PassesShSyntaxCheck()
        {
            var script = WSL.BuildWatcherScript("/home/user/my's repo", "/home/user/my's repo/.git");
            var start = new ProcessStartInfo("sh")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-n");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(script);

            using var proc = Process.Start(start)!;
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();

            Assert.True(proc.ExitCode == 0, stderr);
        }

        [Fact]
        public void RepositorySettings_FindsOverrideForExactAndSubdirectory()
        {
            var settings = new RepositorySettings { GitExecutableOverride = "wsl:Debian:/usr/bin/git" };
            var repoPath = "/tmp/sg-test-override-repo";
            try
            {
                RepositorySettings.RegisterWorkingDirectory(repoPath, settings);
                Assert.Equal("wsl:Debian:/usr/bin/git", RepositorySettings.FindGitExecutableOverride(repoPath));
                Assert.Equal("wsl:Debian:/usr/bin/git", RepositorySettings.FindGitExecutableOverride($"{repoPath}/src/nested"));
                Assert.Null(RepositorySettings.FindGitExecutableOverride($"{repoPath}-other"));
            }
            finally
            {
                settings.GitExecutableOverride = string.Empty;
                RepositorySettings.RegisterWorkingDirectory(repoPath, settings);
            }
        }

        [Fact]
        public void SafeDirectories_ParsesLinuxHintFromWslGit()
        {
            var stderr = "fatal: detected dubious ownership in repository at '/home/user/my repo'\n" +
                         "To add an exception for this directory, call:\n" +
                         "\n\tgit config --global --add safe.directory '/home/user/my repo'\n";
            Assert.True(SafeDirectories.IsUntrustedRepository(stderr));
            Assert.True(SafeDirectories.TryGetSafeDirectoryValue(@"\\wsl.localhost\Ubuntu\home\user\my repo", stderr, out var value));
            Assert.Equal("/home/user/my repo", value);
        }

        [Theory]
        [InlineData("fetch --all", true)]
        [InlineData("pull --rebase", true)]
        [InlineData("push origin main", true)]
        [InlineData("clone https://example.com/repo.git", true)]
        [InlineData("ls-remote origin", true)]
        [InlineData("submodule update --init", true)]
        [InlineData("lfs pull", true)]
        [InlineData("remote update", true)]
        [InlineData("-c core.quotepath=off fetch origin", true)]
        [InlineData("--no-pager -C \"/home/user/my repo\" push", true)]
        [InlineData("status --short", false)]
        [InlineData("log -n 100", false)]
        [InlineData("diff HEAD", false)]
        [InlineData("show HEAD:README.md", false)]
        [InlineData("commit -m \"msg\"", false)]
        [InlineData("add .", false)]
        [InlineData("rev-parse --show-toplevel", false)]
        [InlineData("config --list", false)]
        [InlineData("remote -v", false)]
        [InlineData("branch -a", false)]
        [InlineData("tag -l", false)]
        [InlineData("stash list", false)]
        [InlineData("", false)]
        public void IsRemoteGitCommand_FiltersLocalAndRemoteCommands(string args, bool expected)
        {
            Assert.Equal(expected, WSL.IsRemoteGitCommand(args));
        }

        [Fact]
        public void BuildWslEnvValue_PreservesExistingEntriesAndAddsNew()
        {
            var merged = WSL.BuildWslEnvValue("TERM:EDITOR/u", "LANG", "LC_ALL", "TERM");
            Assert.Equal("TERM:EDITOR/u:LANG:LC_ALL", merged);
        }

        [Fact]
        public void BuildWslProcessArgs_PrependsEnvPathWhenProvided()
        {
            var args = WSL.BuildWslProcessArgs(
                "Ubuntu-24.04",
                "/home/user/my repo",
                "/usr/bin/git",
                ["commit", "-m", "msg"],
                "/home/user/.nvm/versions/node/v22/bin:/usr/bin:/bin");

            Assert.Equal(
                ["-d", "Ubuntu-24.04", "--cd", "/home/user/my repo", "--exec", "env", "PATH=/home/user/.nvm/versions/node/v22/bin:/usr/bin:/bin", "/usr/bin/git", "commit", "-m", "msg"],
                args);
        }

        [Theory]
        [InlineData("commit -m \"msg\"", true)]
        [InlineData("commit --no-verify -m \"msg\"", true)]
        [InlineData("push origin main", true)]
        [InlineData("pull --rebase", true)]
        [InlineData("merge feature/x", true)]
        [InlineData("rebase main", true)]
        [InlineData("cherry-pick abc123", true)]
        [InlineData("revert abc123", true)]
        [InlineData("checkout main", true)]
        [InlineData("switch -c feat", true)]
        [InlineData("worktree add ../wt", true)]
        [InlineData("clone https://example.com/repo.git", true)]
        [InlineData("am patch.mbox", true)]
        [InlineData("flow feature finish test", true)]
        [InlineData("submodule update --init", true)]
        [InlineData("lfs pull", true)]
        [InlineData("-c core.quotepath=off commit -m \"msg\"", true)]
        [InlineData("--no-pager -C \"/home/user/my repo\" push", true)]
        [InlineData("status --short", false)]
        [InlineData("log -n 100", false)]
        [InlineData("diff HEAD", false)]
        [InlineData("show HEAD:README.md", false)]
        [InlineData("add .", false)]
        [InlineData("rev-parse --show-toplevel", false)]
        [InlineData("config --list", false)]
        [InlineData("remote -v", false)]
        [InlineData("branch -a", false)]
        [InlineData("tag -l", false)]
        [InlineData("stash list", false)]
        [InlineData("reset --hard HEAD", false)]
        [InlineData("", false)]
        public void MayRunGitHooks_MatchesHookCapableCommands(string args, bool expected)
        {
            Assert.Equal(expected, WSL.MayRunGitHooks(args));
        }

        [Fact]
        public void ParseShellPathProbeOutput_ExtractsPathBetweenMarkers()
        {
            var noisy = "Welcome to Ubuntu!\n\u001b[32mbanner\u001b[0m\n__SG_PATH_START__/home/u/.nvm/bin:/usr/bin:/bin:/mnt/c/Program Files/Git/cmd__SG_PATH_END__\nbye\n";
            Assert.Equal("/home/u/.nvm/bin:/usr/bin:/bin:/mnt/c/Program Files/Git/cmd", WSL.ParseShellPathProbeOutput(noisy));

            Assert.Null(WSL.ParseShellPathProbeOutput("no markers here"));
            Assert.Null(WSL.ParseShellPathProbeOutput("__SG_PATH_START__relative:only__SG_PATH_END__"));
            Assert.Null(WSL.ParseShellPathProbeOutput("__SG_PATH_START__/usr/bin\n/bin__SG_PATH_END__"));
            Assert.Null(WSL.ParseShellPathProbeOutput(""));
        }

        [Fact]
        public void BuildShellPathProbeScript_RunsInPortableShAndReturnsPath()
        {
            foreach (var interactive in new[] { true, false })
            {
                var syntaxCheck = new ProcessStartInfo("sh")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true,
                };
                syntaxCheck.ArgumentList.Add("-n");
                syntaxCheck.ArgumentList.Add("-c");
                syntaxCheck.ArgumentList.Add(WSL.BuildShellPathProbeScript(interactive));
                using var checkProc = Process.Start(syntaxCheck)!;
                var syntaxErr = checkProc.StandardError.ReadToEnd();
                checkProc.WaitForExit();
                Assert.True(checkProc.ExitCode == 0, syntaxErr);
            }

            var start = new ProcessStartInfo("sh")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(WSL.BuildShellPathProbeScript(interactive: false));
            start.Environment["SHELL"] = "/bin/sh";

            using var proc = Process.Start(start)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();

            var parsed = WSL.ParseShellPathProbeOutput(stdout);
            Assert.NotNull(parsed);
            Assert.Contains("/usr/bin", parsed);
        }

        [Theory]
        [InlineData(@"\\wsl.localhost\Ubuntu\home\user\repo", @"\\wsl.localhost\Ubuntu\home\user\repo", true)]
        [InlineData(@"\\wsl.localhost\Ubuntu\home\user\repo\sub", @"\\wsl.localhost\Ubuntu\home\user\repo", true)]
        [InlineData("//wsl.localhost/Ubuntu/home/user/repo/sub/", @"\\wsl.localhost\Ubuntu\home\user\repo\", true)]
        [InlineData(@"\\wsl.localhost\Ubuntu\home\user\repo2", @"\\wsl.localhost\Ubuntu\home\user\repo", false)]
        [InlineData("/tmp/other", "/tmp/repo", false)]
        [InlineData("", "/tmp/repo", false)]
        public void IsPathUnderDirectory_HandlesExactAndNestedPaths(string candidate, string dir, bool expected)
        {
            Assert.Equal(expected, WSL.IsPathUnderDirectory(candidate, dir));
        }

        [Fact]
        public void BuildWatcherScript_ExitsAndKillsChildOnStdInEof()
        {
            if (OperatingSystem.IsWindows())
                return;

            var tempRoot = Path.Combine(Path.GetTempPath(), $"sg-wsl-watch-{Guid.NewGuid():N}");
            var fakeBin = Path.Combine(tempRoot, "bin");
            var fakeInotify = Path.Combine(fakeBin, "inotifywait");
            var pidFile = Path.Combine(tempRoot, "child.pid");
            try
            {
                Directory.CreateDirectory(Path.Combine(tempRoot, ".git"));
                Directory.CreateDirectory(fakeBin);
                File.WriteAllText(fakeInotify, $"#!/bin/sh\necho $$ > '{pidFile}'\necho READY\nexec sleep 60\n");
                File.SetUnixFileMode(fakeInotify,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                var script = WSL.BuildWatcherScript(tempRoot, Path.Combine(tempRoot, ".git"));
                var start = new ProcessStartInfo("sh")
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(script);
                start.Environment["PATH"] = $"{fakeBin}:{Environment.GetEnvironmentVariable("PATH")}";

                using var proc = Process.Start(start)!;
                var readyLine = proc.StandardOutput.ReadLine();
                Assert.Equal("READY", readyLine);
                Assert.False(proc.HasExited);

                var childPid = int.Parse(File.ReadAllText(pidFile).Trim());

                // Closing stdin must trigger the POSIX fd 3 watchdog and terminate both sh and inotifywait.
                proc.StandardInput.Close();
                Assert.True(proc.WaitForExit(3000), "Watcher script did not exit promptly after stdin EOF.");

                var deadline = DateTime.UtcNow.AddSeconds(2);
                var childGone = false;
                while (DateTime.UtcNow < deadline)
                {
                    try
                    {
                        using var childProc = Process.GetProcessById(childPid);
                        if (childProc.HasExited)
                        {
                            childGone = true;
                            break;
                        }
                    }
                    catch (ArgumentException)
                    {
                        childGone = true;
                        break;
                    }

                    System.Threading.Thread.Sleep(50);
                }

                Assert.True(childGone, $"Child inotifywait PID {childPid} was left orphaned after stdin EOF.");
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [Fact]
        public void TrackProcess_TerminateProcessesForPath_OnlyKillsMatchingRepo()
        {
            var repoA = $"/tmp/sg-track-a-{Guid.NewGuid():N}";
            var repoB = $"/tmp/sg-track-b-{Guid.NewGuid():N}";

            static Process StartSleep()
            {
                var start = new ProcessStartInfo("sh")
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                };
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add("sleep 60");
                return Process.Start(start)!;
            }

            using var procA = StartSleep();
            using var procB = StartSleep();
            using var trackA = WSL.TrackProcess(procA, $"{repoA}/subdir", closeStdInOnStop: true);
            using var trackB = WSL.TrackProcess(procB, repoB, closeStdInOnStop: true);

            try
            {
                WSL.TerminateProcessesForPath(repoA, graceMs: 100);
                Assert.True(procA.WaitForExit(3000), "Process for closed repoA was not terminated.");
                Assert.False(procB.HasExited, "Process for unrelated repoB should remain running.");

                WSL.TerminateAllProcesses(graceMs: 100);
                Assert.True(procB.WaitForExit(3000), "Process for repoB was not terminated on TerminateAllProcesses.");
            }
            finally
            {
                try { if (!procA.HasExited) procA.Kill(true); } catch { }
                try { if (!procB.HasExited) procB.Kill(true); } catch { }
            }
        }
    }
}
