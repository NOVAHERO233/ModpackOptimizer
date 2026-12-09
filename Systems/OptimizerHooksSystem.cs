using System;
using System.Diagnostics;
using System.Threading;
using Microsoft.Xna.Framework;
using ReLogic.Threading;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace ModpackOptimizer.Systems
{
    public class OptimizerHooksSystem : ModSystem
    {
        public static long CulledLightsTotal;
        public static long CulledDustsTotal;
        public static long CulledGoreTotal;
        public static long SkippedRecipeScansTotal;
        public static long CulledCombatTextsTotal;
        public static bool MultiCoreParallelActive;

        public static int ActiveDustEstimate;
        private static bool _recipesDirty;
        private static bool _wasInventoryOpen;
        private static uint _lastFindRecipesTick = uint.MaxValue;
        private static ulong _rngState = 0x9E3779B97F4A7C15UL;

        // Cached per-tick config flags to eliminate repeated config property lookups in hot hooks
        private static bool _cullLights = true;
        private static bool _cullDust = true;
        private static int _dustSoftCap = 1200;
        private static bool _cullGore = true;
        private static bool _throttleRecipes = true;
        private static int _combatTextSoftCap = 50;

        // Cached per-tick screen culling bounds (world pixels / tile indices)
        private static float _cullLeftPx;
        private static float _cullRightPx;
        private static float _cullTopPx;
        private static float _cullBottomPx;
        private static float _dustLeftPx;
        private static float _dustRightPx;
        private static float _dustTopPx;
        private static float _dustBottomPx;
        private static int _cullLeftTile;
        private static int _cullRightTile;
        private static int _cullTopTile;
        private static int _cullBottomTile;
        private static bool _boundsValid;

        public override void Load()
        {
            On_Lighting.AddLight_int_int_float_float_float += Hook_AddLight_Int;
            On_Lighting.AddLight_Vector2_float_float_float += Hook_AddLight_Vec3;
            On_Lighting.AddLight_Vector2_Vector3 += Hook_AddLight_Vector3;
            On_Dust.NewDust += Hook_NewDust;
            On_Gore.NewGore_IEntitySource_Vector2_Vector2_int_float += Hook_NewGore;
            On_Recipe.FindRecipes += Hook_FindRecipes;
            On_CombatText.NewText_Rectangle_Color_string_bool_bool += Hook_NewCombatText;

            SyncCachedConfig();

            bool shouldBoost = Main.dedServ
                ? (ServerOptimizerConfig.Instance?.EnableServerTickStability ?? true)
                : (OptimizerConfig.Instance?.BoostMainThreadPriority ?? true);
            if (shouldBoost)
            {
                try
                {
                    Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
                    Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
                }
                catch
                {
                    // Ignore if OS permissions disallow priority elevation
                }
            }
        }

        public override void Unload()
        {
            On_Lighting.AddLight_int_int_float_float_float -= Hook_AddLight_Int;
            On_Lighting.AddLight_Vector2_float_float_float -= Hook_AddLight_Vec3;
            On_Lighting.AddLight_Vector2_Vector3 -= Hook_AddLight_Vector3;
            On_Dust.NewDust -= Hook_NewDust;
            On_Gore.NewGore_IEntitySource_Vector2_Vector2_int_float -= Hook_NewGore;
            On_Recipe.FindRecipes -= Hook_FindRecipes;
            On_CombatText.NewText_Rectangle_Color_string_bool_bool -= Hook_NewCombatText;

            _boundsValid = false;
            _recipesDirty = false;
            _wasInventoryOpen = false;
            _lastFindRecipesTick = uint.MaxValue;
        }

        private static void SyncCachedConfig()
        {
            OptimizerConfig cfg = OptimizerConfig.Instance;
            if (cfg == null)
                return;

            _cullLights = cfg.EnableOffscreenLightingCulling;
            _cullDust = cfg.EnableOffscreenDustCulling;
            _dustSoftCap = cfg.DustSoftCap;
            _cullGore = cfg.EnableOffscreenGoreCulling;
            _throttleRecipes = cfg.EnableRecipeFindThrottle;
            _combatTextSoftCap = cfg.CombatTextSoftCap;
        }

        public override void PreUpdateEntities()
        {
            SyncCachedConfig();
            UpdateScreenBounds();

            bool forceMultiCore = Main.dedServ
                ? (ServerOptimizerConfig.Instance?.EnableServerTickStability ?? true)
                : (OptimizerConfig.Instance?.ForceMultiCoreLightBlur ?? true);
            if (forceMultiCore)
            {
                if (FastParallel.ForceTasksOnCallingThread)
                    FastParallel.ForceTasksOnCallingThread = false;
                MultiCoreParallelActive = !FastParallel.ForceTasksOnCallingThread;
            }
            else
            {
                MultiCoreParallelActive = !FastParallel.ForceTasksOnCallingThread;
            }
        }

        public override void PostUpdateDusts()
        {
            if (Main.dedServ)
                return;

            int softCap = _dustSoftCap;
            bool cullOffscreen = _cullDust;

            int activeCount = 0;
            for (int i = 0; i < Main.maxDust; i++)
            {
                if (Main.dust[i].active)
                    activeCount++;
            }
            ActiveDustEstimate = activeCount;

            int fadeThreshold = Math.Max(400, softCap * 3 / 4);
            if (activeCount <= fadeThreshold)
                return;

            // Accelerate fade-out on excess dusts, prioritizing offscreen dusts
            float pressure = (activeCount - fadeThreshold) / (float)Math.Max(1, Main.maxDust - fadeThreshold);
            int extraFade = pressure > 0.35f ? 32 : 16;

            for (int i = 0; i < Main.maxDust; i++)
            {
                Dust d = Main.dust[i];
                if (!d.active)
                    continue;

                if (cullOffscreen && _boundsValid && !IsDustNearScreen(d.position))
                {
                    d.alpha += extraFade * 2;
                    d.scale *= 0.88f;
                    if (d.alpha >= 255 || d.scale < 0.12f)
                        d.active = false;
                }
                else if (activeCount > softCap || pressure > 0.25f)
                {
                    d.alpha += extraFade;
                    d.scale *= 0.94f;
                    if (d.alpha >= 255 || d.scale < 0.1f)
                        d.active = false;
                }
            }
        }

        public override void PostUpdateEverything()
        {
            UpdateScreenBounds();

            if (!Main.dedServ && Main.playerInventory && !_wasInventoryOpen && _recipesDirty)
            {
                _recipesDirty = false;
                Recipe.FindRecipes(false);
            }
            _wasInventoryOpen = Main.playerInventory;
        }

        private static void UpdateScreenBounds()
        {
            if (Main.dedServ || Main.gameMenu)
            {
                _boundsValid = false;
                return;
            }

            // Generous margin for lighting: offScreenRange + 360px beyond screen edges
            float margin = Main.offScreenRange + 360f;
            _cullLeftPx = Main.screenPosition.X - margin;
            _cullTopPx = Main.screenPosition.Y - margin;
            _cullRightPx = Main.screenPosition.X + Main.screenWidth + margin;
            _cullBottomPx = Main.screenPosition.Y + Main.screenHeight + margin;

            // Tighter margin for purely visual dust: 160px (~10 tiles) beyond visible screen
            const float dustMargin = 160f;
            _dustLeftPx = Main.screenPosition.X - dustMargin;
            _dustTopPx = Main.screenPosition.Y - dustMargin;
            _dustRightPx = Main.screenPosition.X + Main.screenWidth + dustMargin;
            _dustBottomPx = Main.screenPosition.Y + Main.screenHeight + dustMargin;

            _cullLeftTile = (int)(_cullLeftPx / 16f);
            _cullTopTile = (int)(_cullTopPx / 16f);
            _cullRightTile = (int)(_cullRightPx / 16f);
            _cullBottomTile = (int)(_cullBottomPx / 16f);
            _boundsValid = true;
        }

        private static bool IsTileNearScreen(int i, int j)
        {
            return i >= _cullLeftTile && i <= _cullRightTile && j >= _cullTopTile && j <= _cullBottomTile;
        }

        private static bool IsPointNearScreen(Vector2 pos)
        {
            return pos.X >= _cullLeftPx && pos.X <= _cullRightPx && pos.Y >= _cullTopPx && pos.Y <= _cullBottomPx;
        }

        private static bool IsDustNearScreen(Vector2 pos)
        {
            return pos.X >= _dustLeftPx && pos.X <= _dustRightPx && pos.Y >= _dustTopPx && pos.Y <= _dustBottomPx;
        }

        private static bool FastRoll(int numerator, int denominator)
        {
            _rngState ^= _rngState >> 12;
            _rngState ^= _rngState << 25;
            _rngState ^= _rngState >> 27;
            uint r = (uint)((_rngState * 0x2545F4914F6CDD1DUL) >> 32);
            return (int)(r % (uint)denominator) < numerator;
        }

        private static void Hook_AddLight_Int(On_Lighting.orig_AddLight_int_int_float_float_float orig, int i, int j, float r, float g, float b)
        {
            if (_boundsValid && _cullLights && !IsTileNearScreen(i, j))
            {
                CulledLightsTotal++;
                return;
            }
            orig(i, j, r, g, b);
        }

        private static void Hook_AddLight_Vec3(On_Lighting.orig_AddLight_Vector2_float_float_float orig, Vector2 position, float r, float g, float b)
        {
            if (_boundsValid && _cullLights && !IsPointNearScreen(position))
            {
                CulledLightsTotal++;
                return;
            }
            orig(position, r, g, b);
        }

        private static void Hook_AddLight_Vector3(On_Lighting.orig_AddLight_Vector2_Vector3 orig, Vector2 position, Vector3 rgb)
        {
            if (_boundsValid && _cullLights && !IsPointNearScreen(position))
            {
                CulledLightsTotal++;
                return;
            }
            orig(position, rgb);
        }

        private static int Hook_NewDust(On_Dust.orig_NewDust orig, Vector2 Position, int Width, int Height, int Type, float SpeedX, float SpeedY, int Alpha, Color newColor, float Scale)
        {
            if (!Main.dedServ && _boundsValid && _cullDust)
            {
                if (!IsDustNearScreen(Position))
                {
                    CulledDustsTotal++;
                    return Main.maxDust; // 6000 dummy slot, safe for callers mutating Main.dust[ret]
                }

                int softCap = _dustSoftCap;
                int earlyCap = Math.Max(400, softCap * 2 / 3);
                if (ActiveDustEstimate > earlyCap)
                {
                    int keepNumer = ActiveDustEstimate > softCap + 600 ? 1 : (ActiveDustEstimate > softCap ? 1 : 2);
                    int keepDenom = ActiveDustEstimate > softCap + 600 ? 4 : (ActiveDustEstimate > softCap ? 2 : 3);
                    if (!FastRoll(keepNumer, keepDenom))
                    {
                        CulledDustsTotal++;
                        return Main.maxDust;
                    }
                }
            }
            return orig(Position, Width, Height, Type, SpeedX, SpeedY, Alpha, newColor, Scale);
        }

        private static int Hook_NewGore(On_Gore.orig_NewGore_IEntitySource_Vector2_Vector2_int_float orig, IEntitySource source, Vector2 Position, Vector2 Velocity, int Type, float Scale)
        {
            if (!Main.dedServ && _boundsValid && _cullGore)
            {
                if (!IsPointNearScreen(Position))
                {
                    CulledGoreTotal++;
                    return Main.maxGore; // 600 dummy slot, safe for callers
                }
            }
            return orig(source, Position, Velocity, Type, Scale);
        }

        private static void Hook_FindRecipes(On_Recipe.orig_FindRecipes orig, bool canDelayCheck)
        {
            if (!Main.dedServ && !Main.gameMenu && _throttleRecipes)
            {
                // If inventory is closed, defer recipe scanning until inventory opens
                if (!Main.playerInventory)
                {
                    _recipesDirty = true;
                    SkippedRecipeScansTotal++;
                    return;
                }

                // Deduplicate multiple FindRecipes calls within the same game tick
                if (Main.GameUpdateCount == _lastFindRecipesTick)
                {
                    SkippedRecipeScansTotal++;
                    return;
                }

                _lastFindRecipesTick = Main.GameUpdateCount;
                _recipesDirty = false;
            }
            orig(canDelayCheck);
        }

        private static int Hook_NewCombatText(On_CombatText.orig_NewText_Rectangle_Color_string_bool_bool orig, Rectangle location, Color color, string text, bool dramatic, bool dot)
        {
            if (!Main.dedServ && _boundsValid)
            {
                if (!IsPointNearScreen(location.Center.ToVector2()))
                {
                    CulledCombatTextsTotal++;
                    return Main.maxCombatText;
                }

                int cap = _combatTextSoftCap;
                if (cap < Main.maxCombatText)
                {
                    int active = 0;
                    for (int i = 0; i < Main.maxCombatText; i++)
                    {
                        if (Main.combatText[i].active)
                            active++;
                    }
                    if (active >= cap && !dramatic)
                    {
                        CulledCombatTextsTotal++;
                        return Main.maxCombatText;
                    }
                }
            }
            return orig(location, color, text, dramatic, dot);
        }
    }
}
