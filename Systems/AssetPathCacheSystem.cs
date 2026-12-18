using System;
using System.Collections.Concurrent;
using System.Reflection;
using ReLogic.Content;
using Terraria.ModLoader;

namespace ModpackOptimizer.Systems
{
    /// <summary>
    /// Eliminates repeated Substring and string.Replace allocations in ModContent.SplitName
    /// and ReLogic.Content.AssetPathHelper.CleanPath, which execute on every ModContent.Request
    /// across all 57 mods (especially per-tile ModWall / ModTile glow draws).
    /// </summary>
    public class AssetPathCacheSystem : ModSystem
    {
        private delegate void OrigSplitName(string name, out string domain, out string subName);
        private delegate string OrigCleanPath(string path);

        private readonly struct SplitEntry
        {
            public readonly string Domain;
            public readonly string SubName;

            public SplitEntry(string domain, string subName)
            {
                Domain = domain;
                SubName = subName;
            }
        }

        private const int MaxCacheEntries = 8192;

        private static readonly ConcurrentDictionary<string, SplitEntry> _splitCache =
            new ConcurrentDictionary<string, SplitEntry>(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<string, string> _cleanCache =
            new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        public override bool IsLoadingEnabled(Mod mod) => !Terraria.Main.dedServ;

        public override void Load()
        {
            if (Terraria.Main.dedServ)
                return;

            const BindingFlags AnyPubStatic = BindingFlags.Public | BindingFlags.Static;

            MethodInfo splitMi = typeof(ModContent).GetMethod(
                "SplitName",
                AnyPubStatic,
                null,
                new[] { typeof(string), typeof(string).MakeByRefType(), typeof(string).MakeByRefType() },
                null);
            if (splitMi != null)
            {
                MonoModHooks.Add(splitMi, HookSplitName);
            }

            MethodInfo cleanMi = typeof(AssetPathHelper).GetMethod(
                "CleanPath",
                AnyPubStatic,
                null,
                new[] { typeof(string) },
                null);
            if (cleanMi != null)
            {
                MonoModHooks.Add(cleanMi, HookCleanPath);
            }
        }

        public override void Unload()
        {
            _splitCache.Clear();
            _cleanCache.Clear();
        }

        private static bool IsEnabled()
        {
            OptimizerConfig cfg = OptimizerConfig.Instance;
            return cfg == null || cfg.EnableZeroAllocEngineHooks;
        }

        private static void HookSplitName(OrigSplitName orig, string name, out string domain, out string subName)
        {
            if (name != null && IsEnabled())
            {
                if (_splitCache.TryGetValue(name, out SplitEntry entry))
                {
                    domain = entry.Domain;
                    subName = entry.SubName;
                    return;
                }

                orig(name, out domain, out subName);
                if (name.Length <= 256)
                {
                    if (_splitCache.Count >= MaxCacheEntries)
                        _splitCache.Clear();
                    _splitCache.TryAdd(name, new SplitEntry(domain, subName));
                }
                return;
            }

            orig(name, out domain, out subName);
        }

        private static string HookCleanPath(OrigCleanPath orig, string path)
        {
            if (path != null && IsEnabled())
            {
                if (_cleanCache.TryGetValue(path, out string cleaned))
                    return cleaned;

                cleaned = orig(path);
                if (cleaned != null && path.Length <= 256)
                {
                    if (_cleanCache.Count >= MaxCacheEntries)
                        _cleanCache.Clear();
                    _cleanCache.TryAdd(path, cleaned);
                }
                return cleaned;
            }

            return orig(path);
        }
    }
}
