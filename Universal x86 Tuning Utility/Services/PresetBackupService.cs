using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Universal_x86_Tuning_Utility.Services
{
    public sealed record PresetBackupResult(int CustomPresetCount, int AdaptivePresetCount);

    public static class PresetBackupService
    {
        private const string BackupFormat = "UXTU Preset Backup";
        private const int BackupVersion = 1;
        private const long MaximumBackupSize = 64 * 1024 * 1024;
        private const string AdaptiveFile = "adaptivePresets.json";

        private static readonly IReadOnlyDictionary<string, string> CustomPresetFiles = new Dictionary<string, string>
        {
            ["amdApu"] = "apuPresets.json",
            ["amdDesktop"] = "amdDtCpuPresets.json",
            ["amdLegacy"] = PresetCatalogService.LegacyPresetFile,
            ["intel"] = "intelPresets.json"
        };

        public static async Task<PresetBackupResult> ExportAsync(string presetDirectory, string destinationPath)
        {
            var destination = Path.GetFullPath(destinationPath);
            if (CustomPresetFiles.Values.Append(AdaptiveFile).Any(name =>
                string.Equals(Path.GetFullPath(Path.Combine(presetDirectory, name)), destination, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException();

            var customPresets = new JObject();
            var customCount = 0;

            foreach (var entry in CustomPresetFiles)
            {
                var presets = await ReadPresetObjectAsync<Preset>(Path.Combine(presetDirectory, entry.Value));
                customPresets[entry.Key] = presets;
                customCount += presets.Count;
            }

            var adaptivePresets = await ReadPresetObjectAsync<AdaptivePreset>(Path.Combine(presetDirectory, AdaptiveFile));
            var backup = new JObject
            {
                ["format"] = BackupFormat,
                ["version"] = BackupVersion,
                ["createdUtc"] = DateTime.UtcNow.ToString("O"),
                ["customPresets"] = customPresets,
                ["adaptivePresets"] = adaptivePresets
            };

            var contents = Encoding.UTF8.GetBytes(backup.ToString(Formatting.Indented));
            if (contents.Length > MaximumBackupSize)
                throw new InvalidDataException();
            await WriteAtomicAsync(destination, contents);
            return new PresetBackupResult(customCount, adaptivePresets.Count);
        }

        public static async Task<PresetBackupResult> ImportAsync(string presetDirectory, string sourcePath)
        {
            var file = new FileInfo(sourcePath);
            if (!file.Exists || file.Length == 0 || file.Length > MaximumBackupSize)
            {
                throw new InvalidDataException();
            }

            var backup = ParseObject(await File.ReadAllTextAsync(sourcePath));

            if (!JToken.DeepEquals(backup["format"], new JValue(BackupFormat)) ||
                !JToken.DeepEquals(backup["version"], new JValue(BackupVersion)) ||
                backup["customPresets"] is not JObject customPresets ||
                backup["adaptivePresets"] is not JObject adaptivePresets)
            {
                throw new InvalidDataException();
            }

            var preparedFiles = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            var customCount = 0;

            foreach (var entry in CustomPresetFiles)
            {
                if (entry.Key == "amdLegacy" && customPresets[entry.Key] == null) continue;
                if (customPresets[entry.Key] is not JObject imported)
                {
                    throw new InvalidDataException();
                }

                ValidatePresets<Preset>(imported);
                if (!imported.HasValues) continue;
                var path = Path.Combine(presetDirectory, entry.Value);
                var merged = await ReadPresetObjectAsync<Preset>(path);
                MergePresets(merged, imported);
                preparedFiles[path] = merged;
                customCount += imported.Count;
            }

            ValidatePresets<AdaptivePreset>(adaptivePresets);
            if (adaptivePresets.HasValues)
            {
                var adaptivePath = Path.Combine(presetDirectory, AdaptiveFile);
                var mergedAdaptive = await ReadPresetObjectAsync<AdaptivePreset>(adaptivePath);
                MergePresets(mergedAdaptive, adaptivePresets);
                preparedFiles[adaptivePath] = mergedAdaptive;
            }

            await WritePresetFilesAsync(preparedFiles);
            return new PresetBackupResult(customCount, adaptivePresets.Count);
        }

        private static async Task<JObject> ReadPresetObjectAsync<T>(string path) where T : class
        {
            if (!File.Exists(path))
            {
                return new JObject();
            }

            var json = await File.ReadAllTextAsync(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new JObject();
            }

            var presets = ParseObject(json);
            ValidatePresets<T>(presets);
            return presets;
        }

        private static JObject ParseObject(string json)
        {
            try
            {
                using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
                var result = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                while (reader.Read())
                    if (reader.TokenType != JsonToken.Comment) throw new InvalidDataException();
                return result;
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException(null, exception);
            }
        }

        private static void ValidatePresets<T>(JObject presets) where T : class
        {
            try
            {
                foreach (var preset in presets.Properties())
                    if (string.IsNullOrWhiteSpace(preset.Name) || preset.Value is not JObject settings || settings.ToObject<T>() == null)
                        throw new InvalidDataException();
            }
            catch (Exception exception) when (exception is JsonException or FormatException or OverflowException or InvalidCastException)
            {
                throw new InvalidDataException(null, exception);
            }
        }

        private static void MergePresets(JObject destination, JObject source)
        {
            foreach (var property in source.Properties())
            {
                destination[property.Name] = property.Value.DeepClone();
            }
        }

        private static async Task WritePresetFilesAsync(IReadOnlyDictionary<string, JObject> files)
        {
            var written = new Stack<(string Path, byte[]? Original)>();

            try
            {
                foreach (var file in files)
                {
                    var original = File.Exists(file.Key) ? await File.ReadAllBytesAsync(file.Key) : null;
                    await WriteAtomicAsync(file.Key, Encoding.UTF8.GetBytes(file.Value.ToString(Formatting.Indented)));
                    written.Push((file.Key, original));
                }
            }
            catch
            {
                foreach (var (path, original) in written)
                {
                    if (original == null)
                        File.Delete(path);
                    else
                        await WriteAtomicAsync(path, original);
                }

                throw;
            }
        }

        private static async Task WriteAtomicAsync(string path, byte[] contents)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new InvalidOperationException();
            Directory.CreateDirectory(directory);
            var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

            try
            {
                await File.WriteAllBytesAsync(temporaryPath, contents);
                File.Move(temporaryPath, path, true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }
    }
}
