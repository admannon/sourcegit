using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using Avalonia.Collections;

namespace SourceGit.Models
{
    public class RepositorySettings
    {
        public string DefaultRemote
        {
            get;
            set;
        } = string.Empty;

        public int PreferredMergeMode
        {
            get;
            set;
        } = 0;

        public string ConventionalTypesOverride
        {
            get;
            set;
        } = string.Empty;

        public bool EnableRecursiveWhenAutoUpdatingSubmodules
        {
            get;
            set;
        } = true;

        public bool AskBeforeAutoUpdatingSubmodules
        {
            get;
            set;
        } = false;

        public string PreferredOpenAIService
        {
            get;
            set;
        } = "---";

        public AvaloniaList<CommitTemplate> CommitTemplates
        {
            get;
            set;
        } = [];

        public AvaloniaList<CustomAction> CustomActions
        {
            get;
            set;
        } = [];

        public string GitExecutableOverride
        {
            get;
            set;
        } = string.Empty;

        public static void RegisterWorkingDirectory(string workDir, RepositorySettings settings)
        {
            if (string.IsNullOrWhiteSpace(workDir) || settings == null)
                return;

            var key = NormalizeDirKey(workDir);
            if (string.IsNullOrEmpty(settings.GitExecutableOverride))
                _gitOverrideByWorkDir.TryRemove(key, out _);
            else
                _gitOverrideByWorkDir[key] = settings.GitExecutableOverride;
        }

        public static string FindGitExecutableOverride(string workDir)
        {
            if (string.IsNullOrWhiteSpace(workDir) || _gitOverrideByWorkDir.IsEmpty)
                return null;

            var normalized = NormalizeDirKey(workDir);
            if (_gitOverrideByWorkDir.TryGetValue(normalized, out var exact))
                return exact;

            // Match commands executed in a subdirectory of a registered repository.
            var bestLen = -1;
            string bestOverride = null;
            foreach (var kv in _gitOverrideByWorkDir)
            {
                if (normalized.Length > kv.Key.Length &&
                    normalized[kv.Key.Length] == '/' &&
                    normalized.StartsWith(kv.Key, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
                    kv.Key.Length > bestLen)
                {
                    bestLen = kv.Key.Length;
                    bestOverride = kv.Value;
                }
            }

            return bestOverride;
        }

        private static string NormalizeDirKey(string dir)
        {
            var normalized = dir.Replace('\\', '/').TrimEnd('/');
            return OperatingSystem.IsLinux() ? normalized : normalized.ToLowerInvariant();
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _gitOverrideByWorkDir = new();

        public static RepositorySettings Get(string gitCommonDir)
        {
            var fileInfo = new FileInfo(Path.Combine(gitCommonDir, "sourcegit.settings"));
            var fullpath = fileInfo.FullName;
            if (_cache.TryGetValue(fullpath, out var setting))
                return setting;

            if (!File.Exists(fullpath))
            {
                setting = new();
            }
            else
            {
                try
                {
                    using var stream = File.OpenRead(fullpath);
                    setting = JsonSerializer.Deserialize(stream, JsonCodeGen.Default.RepositorySettings);
                }
                catch
                {
                    setting = new();
                }
            }

            // Serialize setting again to make sure there are no unnecessary whitespaces.
            Task.Run(() =>
            {
                var formatted = JsonSerializer.Serialize(setting, JsonCodeGen.Default.RepositorySettings);
                setting._orgHash = HashContent(formatted);
            });

            setting._file = fullpath;
            _cache.Add(fullpath, setting);
            return setting;
        }

        public void Save()
        {
            try
            {
                var content = JsonSerializer.Serialize(this, JsonCodeGen.Default.RepositorySettings);
                var hash = HashContent(content);
                if (!hash.Equals(_orgHash, StringComparison.Ordinal))
                {
                    var tmpfile = $"{_file}.tmp";
                    File.WriteAllText(tmpfile, content);
                    File.Move(tmpfile, _file, true);
                    _orgHash = hash;
                }
            }
            catch
            {
                // Ignore save errors
            }
        }

        public CustomAction AddNewCustomAction()
        {
            var act = new CustomAction() { Name = "Unnamed Action" };
            CustomActions.Add(act);
            return act;
        }

        public void RemoveCustomAction(CustomAction act)
        {
            if (act != null)
                CustomActions.Remove(act);
        }

        public void MoveCustomActionUp(CustomAction act)
        {
            var idx = CustomActions.IndexOf(act);
            if (idx > 0)
                CustomActions.Move(idx - 1, idx);
        }

        public void MoveCustomActionDown(CustomAction act)
        {
            var idx = CustomActions.IndexOf(act);
            if (idx < CustomActions.Count - 1)
                CustomActions.Move(idx + 1, idx);
        }

        private static string HashContent(string source)
        {
            var hash = MD5.HashData(Encoding.Default.GetBytes(source));
            return Convert.ToHexStringLower(hash);
        }

        private static Dictionary<string, RepositorySettings> _cache = new();
        private string _file = string.Empty;
        private string _orgHash = string.Empty;
    }
}
