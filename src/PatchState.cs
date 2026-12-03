using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexZhLauncher
{
    internal sealed class PatchRecord
    {
        public string InstallPath;
        public string RulesSignature;
        public int CriticalMiss;
        /// <summary>旧字段：app.asar 的数据区起点。新代码请用 <see cref="DataOffsets"/>。</summary>
        public long DataOffset;
        /// <summary>旧字段：app.asar 的长度/时间戳。新代码请用 <see cref="AsarSizes"/>/<see cref="AsarTicks"/>。</summary>
        public long AsarSize;
        /// <inheritdoc cref="AsarSize"/>
        public long AsarTicks;
        public long ExeSize;
        public long ExeTicks;
        public List<PatchEntryRecord> Entries = new List<PatchEntryRecord>();

        /// <summary>26.1123 起：每个被扫过的 asar 的数据区起点，键是文件名。</summary>
        public Dictionary<string, long> DataOffsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        /// <summary>每个被扫过的 asar 的长度，键是文件名。</summary>
        public Dictionary<string, long> AsarSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        /// <summary>每个被扫过的 asar 的最后写入时间（UTC ticks），键是文件名。</summary>
        public Dictionary<string, long> AsarTicksByArchive = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 取某条记录所在 asar 的数据区起点。
        /// 旧 state 没有多 asar 字段时，所有记录都当它在 app.asar 里。
        /// </summary>
        public long DataOffsetFor(string archiveName)
        {
            long value;
            if (DataOffsets != null && DataOffsets.TryGetValue(archiveName, out value)) return value;
            return DataOffset;
        }

        /// <summary>取某个 asar 的长度；旧 state 只记了 app.asar 一个值。</summary>
        public long AsarSizeFor(string archiveName)
        {
            long value;
            if (AsarSizes != null && AsarSizes.TryGetValue(archiveName, out value)) return value;
            if (IsAppAsar(archiveName)) return AsarSize;
            return 0;
        }

        /// <summary>取某个 asar 的时间戳；旧 state 只记了 app.asar 一个值。</summary>
        public long AsarTicksFor(string archiveName)
        {
            long value;
            if (AsarTicksByArchive != null && AsarTicksByArchive.TryGetValue(archiveName, out value)) return value;
            if (IsAppAsar(archiveName)) return AsarTicks;
            return 0;
        }

        private static bool IsAppAsar(string archiveName)
        {
            return String.Equals(archiveName, LocalizationPaths.AppAsarName, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed class LocalizationState
    {
        public int SchemaVersion = 2;
        public string Mode;
        public string SourcePath;
        public string InstallPath;
        public string Version;
        public string Language;
        public string PatchedAt;
        public PatchRecord Patch;
    }

    /// <summary>
    /// 读取/写入 %USERPROFILE%\.codex\codex-zh\state.json，并实现快路径判定。
    /// 字段名与语义必须与 localize/CodexZh.ps1 完全一致：
    /// CodexDiscovery.CopyCameFromStorePackage 依赖顶层的 mode/sourcePath。
    /// </summary>
    internal static class PatchState
    {
        public static LocalizationState Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var text = File.ReadAllText(path, Encoding.UTF8);
                var serializer = CreateSerializer();
                var raw = serializer.Deserialize<Dictionary<string, object>>(text);
                if (raw == null) return null;
                return FromRaw(raw);
            }
            catch
            {
                return null;
            }
        }

        private static LocalizationState FromRaw(Dictionary<string, object> raw)
        {
            var state = new LocalizationState();
            state.SchemaVersion = (int)GetInt64(raw, "schemaVersion");
            state.Mode = GetString(raw, "mode");
            state.SourcePath = GetString(raw, "sourcePath");
            state.InstallPath = GetString(raw, "installPath");
            state.Version = GetString(raw, "version");
            state.Language = GetString(raw, "language");
            state.PatchedAt = GetString(raw, "patchedAt");

            object patchValue;
            if (!TryGetValueIgnoreCase(raw, "patch", out patchValue)) return state;
            var patchRaw = patchValue as Dictionary<string, object>;
            if (patchRaw == null) return state;

            var patch = new PatchRecord();
            patch.InstallPath = GetString(patchRaw, "installPath");
            patch.RulesSignature = GetString(patchRaw, "rulesSignature");
            patch.CriticalMiss = (int)GetInt64(patchRaw, "criticalMiss");
            patch.DataOffset = GetInt64(patchRaw, "dataOffset");
            patch.AsarSize = GetInt64(patchRaw, "asarSize");
            patch.AsarTicks = GetInt64(patchRaw, "asarTicks");
            patch.ExeSize = GetInt64(patchRaw, "exeSize");
            patch.ExeTicks = GetInt64(patchRaw, "exeTicks");

            // 26.1123 起 state 多了按 asar 分组的三个表；旧 state 没有这些键，
            // 上面的单值字段仍然有效，DataOffsetFor 等方法会自动回退。
            ReadLongMap(patchRaw, "dataOffsets", patch.DataOffsets);
            ReadLongMap(patchRaw, "asarSizes", patch.AsarSizes);
            ReadLongMap(patchRaw, "asarTicksByArchive", patch.AsarTicksByArchive);

            object entriesValue;
            if (TryGetValueIgnoreCase(patchRaw, "entries", out entriesValue) && entriesValue != null)
            {
                var list = entriesValue as IList;
                if (list != null && !(entriesValue is string))
                {
                    foreach (var item in list)
                    {
                        var entry = ParseEntry(item as Dictionary<string, object>);
                        if (entry != null) patch.Entries.Add(entry);
                    }
                }
                else
                {
                    // PowerShell 的 @($object) 把单个对象也当成一条记录。
                    var entry = ParseEntry(entriesValue as Dictionary<string, object>);
                    if (entry != null) patch.Entries.Add(entry);
                }
            }

            state.Patch = patch;
            return state;
        }

        private static PatchEntryRecord ParseEntry(Dictionary<string, object> raw)
        {
            if (raw == null) return null;
            var record = new PatchEntryRecord
            {
                Id = GetString(raw, "id"),
                Archive = GetString(raw, "archive"),
                Path = GetString(raw, "path"),
                Offset = GetInt64(raw, "offset"),
                Size = GetInt64(raw, "size"),
                Needle = GetString(raw, "needle"),
                Context = GetString(raw, "context")
            };
            // 旧 state 没有 archive 字段：那时只有 app.asar 一个包，记录必然在里面。
            if (String.IsNullOrEmpty(record.Archive))
                record.Archive = LocalizationPaths.AppAsarName;
            return record;
        }

        private static void ReadLongMap(Dictionary<string, object> raw, string key,
            Dictionary<string, long> target)
        {
            object value;
            if (!TryGetValueIgnoreCase(raw, key, out value) || value == null) return;
            var dict = value as Dictionary<string, object>;
            if (dict == null) return;
            foreach (var pair in dict)
            {
                if (String.IsNullOrEmpty(pair.Key) || pair.Value == null) continue;
                try
                {
                    target[pair.Key] = Convert.ToInt64(pair.Value, CultureInfo.InvariantCulture);
                }
                catch
                {
                    // 坏值跳过，等同于“这个 asar 没记录”，IsStillValid 会判 false。
                }
            }
        }

        public static void Save(string path, LocalizationState state)
        {
            var dir = Path.GetDirectoryName(path);
            if (!String.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var patch = new Dictionary<string, object>();
            patch["installPath"] = state.Patch.InstallPath;
            patch["rulesSignature"] = state.Patch.RulesSignature;
            patch["criticalMiss"] = state.Patch.CriticalMiss;
            patch["dataOffset"] = state.Patch.DataOffset;
            patch["asarSize"] = state.Patch.AsarSize;
            patch["asarTicks"] = state.Patch.AsarTicks;
            patch["exeSize"] = state.Patch.ExeSize;
            patch["exeTicks"] = state.Patch.ExeTicks;

            // 多 asar 表只在真的有内容时写，旧工具读到这个 state 不会多出陌生键。
            WriteLongMap(patch, "dataOffsets", state.Patch.DataOffsets);
            WriteLongMap(patch, "asarSizes", state.Patch.AsarSizes);
            WriteLongMap(patch, "asarTicksByArchive", state.Patch.AsarTicksByArchive);

            var entries = new List<Dictionary<string, object>>();
            foreach (var entry in state.Patch.Entries)
            {
                var item = new Dictionary<string, object>();
                item["id"] = entry.Id;
                // 始终写 archive：新工具读旧 state 才能区分“记录在哪个包”。
                if (!String.IsNullOrEmpty(entry.Archive)) item["archive"] = entry.Archive;
                item["path"] = entry.Path;
                item["offset"] = entry.Offset;
                item["size"] = entry.Size;
                item["needle"] = entry.Needle;
                item["context"] = entry.Context;
                entries.Add(item);
            }
            patch["entries"] = entries;

            var root = new Dictionary<string, object>();
            root["schemaVersion"] = state.SchemaVersion;
            root["mode"] = state.Mode;
            root["sourcePath"] = state.SourcePath;
            root["installPath"] = state.InstallPath;
            root["version"] = state.Version;
            root["language"] = state.Language;
            root["patchedAt"] = state.PatchedAt;
            root["patch"] = patch;

            var serializer = CreateSerializer();
            File.WriteAllText(path, serializer.Serialize(root), new UTF8Encoding(false));
        }

        /// <summary>
        /// 与 CodexZh.ps1 的 Test-PatchRecordStillValid 对应。
        /// 任何一项不成立或任何异常都返回 false（宁可慢也不能错）。
        /// </summary>
        public static bool IsStillValid(LocalizationState state, string targetApp,
            string nowVersion, string signature)
        {
            try
            {
                if (state == null || state.Patch == null) return false;
                var patch = state.Patch;

                if (patch.CriticalMiss > 0) return false;
                if (!String.Equals(patch.RulesSignature, signature, StringComparison.OrdinalIgnoreCase))
                    return false;

                if (String.IsNullOrWhiteSpace(nowVersion) ||
                    String.Equals(nowVersion, "unknown", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!String.Equals(state.Version, nowVersion, StringComparison.OrdinalIgnoreCase))
                    return false;

                if (String.IsNullOrWhiteSpace(patch.InstallPath) ||
                    !String.Equals(patch.InstallPath, targetApp, StringComparison.OrdinalIgnoreCase))
                    return false;

                var exePath = LocalizationPaths.ResolveExecutable(targetApp);
                if (!File.Exists(exePath)) return false;

                // 旧 state 只记了 app.asar；新 state 记了所有扫过的包。
                // 两种都按“记录涉及到的每个 asar 都必须存在且未变”来验。
                var archiveNames = new List<string>();
                if (patch.AsarSizes != null)
                {
                    foreach (var name in patch.AsarSizes.Keys)
                    {
                        if (!String.IsNullOrEmpty(name)) archiveNames.Add(name);
                    }
                }
                if (archiveNames.Count == 0)
                {
                    archiveNames.Add(LocalizationPaths.AppAsarName);
                    // 旧 state 的记录可能其实落在别的包里（理论上不会，但别赌）。
                    if (patch.Entries != null)
                    {
                        foreach (var record in patch.Entries)
                        {
                            if (record == null || String.IsNullOrEmpty(record.Archive)) continue;
                            if (!archiveNames.Contains(record.Archive)) archiveNames.Add(record.Archive);
                        }
                    }
                }

                foreach (var archiveName in archiveNames)
                {
                    var archivePath = Path.Combine(targetApp, "resources", archiveName);
                    if (!File.Exists(archivePath)) return false;
                    var archiveInfo = new FileInfo(archivePath);
                    if (archiveInfo.Length != patch.AsarSizeFor(archiveName)) return false;
                    if (archiveInfo.LastWriteTimeUtc.Ticks != patch.AsarTicksFor(archiveName)) return false;
                }

                var exe = new FileInfo(exePath);
                if (exe.Length != patch.ExeSize) return false;
                if (exe.LastWriteTimeUtc.Ticks != patch.ExeTicks) return false;

                if (patch.Entries == null || patch.Entries.Count == 0) return false;

                foreach (var record in patch.Entries)
                {
                    if (record == null) return false;
                    if (String.IsNullOrEmpty(record.Needle)) return false;
                    var recordArchive = String.IsNullOrEmpty(record.Archive)
                        ? LocalizationPaths.AppAsarName
                        : record.Archive;
                    var recordPath = Path.Combine(targetApp, "resources", recordArchive);
                    var recordDataOffset = patch.DataOffsetFor(recordArchive);
                    if (!AsarArchive.EntryContains(recordPath, recordDataOffset,
                            record.Offset, record.Size, record.Needle))
                        return false;
                    if (!String.IsNullOrEmpty(record.Context) &&
                        !AsarArchive.EntryContains(recordPath, recordDataOffset,
                            record.Offset, record.Size, record.Context))
                        return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void WriteLongMap(Dictionary<string, object> patch, string key,
            Dictionary<string, long> source)
        {
            if (source == null || source.Count == 0) return;
            var copy = new Dictionary<string, object>();
            foreach (var pair in source)
            {
                if (String.IsNullOrEmpty(pair.Key)) continue;
                copy[pair.Key] = pair.Value;
            }
            if (copy.Count > 0) patch[key] = copy;
        }

        private static JavaScriptSerializer CreateSerializer()
        {
            var serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = Int32.MaxValue;
            serializer.RecursionLimit = 512;
            return serializer;
        }

        private static bool TryGetValueIgnoreCase(Dictionary<string, object> dict, string key, out object value)
        {
            if (dict.TryGetValue(key, out value)) return true;
            foreach (var pair in dict)
            {
                if (String.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = pair.Value;
                    return true;
                }
            }
            value = null;
            return false;
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            object value;
            if (!TryGetValueIgnoreCase(dict, key, out value) || value == null) return null;
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static long GetInt64(Dictionary<string, object> dict, string key)
        {
            object value;
            if (!TryGetValueIgnoreCase(dict, key, out value) || value == null) return 0;
            try { return Convert.ToInt64(value, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }
    }
}
