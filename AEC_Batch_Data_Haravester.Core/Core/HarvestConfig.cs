using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AEC_Batch_Data_Haravester.Core
{
    /// <summary>
    /// Declarative JSON/JSONC configuration loaded from <c>AEC_HARVEST_CONFIG</c> or
    /// passed explicitly to CLI commands. Controls entity/layer filtering and default
    /// extraction switches (explicit environment variables still take precedence).
    /// </summary>
    public sealed class HarvestConfig
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        public string[] IncludeEntityTypes { get; set; } = Array.Empty<string>();

        public string[] ExcludeEntityTypes { get; set; } = Array.Empty<string>();

        public string[] IncludeLayers { get; set; } = Array.Empty<string>();

        public string[] ExcludeLayers { get; set; } = Array.Empty<string>();

        public bool IncludePaperSpace { get; set; } = true;

        public bool? Nested { get; set; }

        public bool? ExcelSafe { get; set; }

        public bool? Utf8Bom { get; set; }

        public bool? Json { get; set; }

        public bool? Metadata { get; set; }

        public bool? XData { get; set; }

        public static HarvestConfig LoadFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Configuration file path is blank.", nameof(path));
            }

            string fullPath = Path.GetFullPath(path.Trim());
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException(
                    "Harvest config file not found: " + fullPath, fullPath);
            }

            try
            {
                return Parse(File.ReadAllText(fullPath));
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    "Invalid JSON in harvest config '" + fullPath + "': " + ex.Message, ex);
            }
        }

        public static HarvestConfig Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new InvalidOperationException("Harvest config JSON is empty.");
            }

            HarvestConfig? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<HarvestConfig>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    "Invalid JSON in harvest config: " + ex.Message, ex);
            }

            if (parsed is null)
            {
                throw new InvalidOperationException("Harvest config JSON evaluated to null.");
            }

            parsed.IncludeEntityTypes = NormalizeList(parsed.IncludeEntityTypes);
            parsed.ExcludeEntityTypes = NormalizeList(parsed.ExcludeEntityTypes);
            parsed.IncludeLayers = NormalizeList(parsed.IncludeLayers);
            parsed.ExcludeLayers = NormalizeList(parsed.ExcludeLayers);
            return parsed;
        }

        private static string[] NormalizeList(string[]? values)
        {
            if (values is null || values.Length == 0)
            {
                return Array.Empty<string>();
            }

            var cleaned = new List<string>(values.Length);
            foreach (string? value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    cleaned.Add(value.Trim());
                }
            }

            return cleaned.Count == 0 ? Array.Empty<string>() : cleaned.ToArray();
        }
    }

    /// <summary>
    /// Compiled case-insensitive entity/layer filter derived from <see cref="HarvestConfig"/>.
    /// </summary>
    public sealed class HarvestFilter
    {
        public static HarvestFilter All { get; } = new(
            includePaperSpace: true,
            includeEntityTypes: null,
            excludeEntityTypes: null,
            includeLayers: null,
            excludeLayers: null);

        private readonly HashSet<string>? _includeEntityTypes;
        private readonly HashSet<string>? _excludeEntityTypes;
        private readonly HashSet<string>? _includeLayers;
        private readonly HashSet<string>? _excludeLayers;

        private HarvestFilter(
            bool includePaperSpace,
            HashSet<string>? includeEntityTypes,
            HashSet<string>? excludeEntityTypes,
            HashSet<string>? includeLayers,
            HashSet<string>? excludeLayers)
        {
            IncludePaperSpace = includePaperSpace;
            _includeEntityTypes = includeEntityTypes;
            _excludeEntityTypes = excludeEntityTypes;
            _includeLayers = includeLayers;
            _excludeLayers = excludeLayers;
        }

        public bool IncludePaperSpace { get; }

        public static HarvestFilter FromConfig(HarvestConfig? config)
        {
            if (config is null)
            {
                return All;
            }

            HashSet<string>? includeTypes = ToSet(config.IncludeEntityTypes);
            HashSet<string>? excludeTypes = ToSet(config.ExcludeEntityTypes);
            HashSet<string>? includeLayers = ToSet(config.IncludeLayers);
            HashSet<string>? excludeLayers = ToSet(config.ExcludeLayers);

            if (config.IncludePaperSpace
                && includeTypes is null
                && excludeTypes is null
                && includeLayers is null
                && excludeLayers is null)
            {
                return All;
            }

            return new HarvestFilter(
                config.IncludePaperSpace,
                includeTypes,
                excludeTypes,
                includeLayers,
                excludeLayers);
        }

        public bool Matches(HarvestRow row)
        {
            if (_includeEntityTypes is not null && !_includeEntityTypes.Contains(row.EntityType))
            {
                return false;
            }

            if (_excludeEntityTypes is not null && _excludeEntityTypes.Contains(row.EntityType))
            {
                return false;
            }

            if (_includeLayers is not null && !_includeLayers.Contains(row.Layer))
            {
                return false;
            }

            if (_excludeLayers is not null && _excludeLayers.Contains(row.Layer))
            {
                return false;
            }

            return true;
        }

        private static HashSet<string>? ToSet(string[]? values)
        {
            if (values is null || values.Length == 0)
            {
                return null;
            }

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    set.Add(value.Trim());
                }
            }

            return set.Count == 0 ? null : set;
        }
    }
}
