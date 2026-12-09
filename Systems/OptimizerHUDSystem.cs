using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;
using System.Text;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ModLoader;
using Terraria.UI;

namespace ModpackOptimizer.Systems
{
    public class OptimizerHUDSystem : ModSystem
    {
        private static bool _hudOverrideActive;
        private static bool _bossLowLatencyActive;
        private static GCLatencyMode _savedLatencyMode = GCLatencyMode.Interactive;

        // FPS & Frame time tracking
        private static readonly Stopwatch _frameTimer = Stopwatch.StartNew();
        private static double _smoothedFrameMs = 16.67;
        private static int _activeProjCount;
        private static int _activeNpcCount;

        // 4Hz cached HUD text & single reusable layer (zero per-frame heap/string allocations)
        private static readonly StringBuilder _hudSb = new StringBuilder(512);
        private static readonly long HudRefreshIntervalTicks = Stopwatch.Frequency / 4; // 4 Hz (250ms)
        private static long _lastHudRefreshTs;
        private static string _cachedHudText;
        private static Vector2 _cachedHudSize;
        private static LegacyGameInterfaceLayer _cachedHudLayer;
        private static readonly Color _hudBgColor = new Color(15, 20, 30, 185);
        private static readonly Color _hudTextColor = new Color(180, 255, 220);
        private static readonly Color _hudShadowColor = new Color(0, 0, 0, 200);
        private static readonly Vector2 _hudScale = new Vector2(0.85f);
        private static readonly Vector2 _shadowOffset = new Vector2(1.5f, 1.5f);

        public static bool IsHudCurrentlyVisible { get; private set; }
        public static double CurrentFPS => _smoothedFrameMs > 0.01 ? 1000.0 / _smoothedFrameMs : 0;

        internal static void SampleFrameTiming()
        {
            double dtMs = _frameTimer.Elapsed.TotalMilliseconds;
            _frameTimer.Restart();
            if (dtMs > 0 && dtMs < 500)
                _smoothedFrameMs = _smoothedFrameMs * 0.9 + dtMs * 0.1;
        }

        public override void Unload()
        {
            IsHudCurrentlyVisible = false;
            _cachedHudLayer = null;
            _cachedHudText = null;
            _hudSb.Clear();
            _lastHudRefreshTs = 0;
            RestoreLatencyMode();
        }

        public override void PostUpdateEverything()
        {
            // Smart GC Pacing: reduce GC stutter spikes during active boss fights (both client & dedicated server)
            bool enableGcPacing = Main.dedServ
                ? (ServerOptimizerConfig.Instance?.EnableServerTickStability ?? true)
                : (OptimizerConfig.Instance?.EnableSmartGCPacing ?? true);
            bool bossActive = !Main.gameMenu && Main.CurrentFrameFlags.AnyActiveBossNPC;

            if (enableGcPacing && bossActive)
            {
                if (!_bossLowLatencyActive)
                {
                    _savedLatencyMode = GCSettings.LatencyMode;
                    if (_savedLatencyMode != GCLatencyMode.SustainedLowLatency)
                    {
                        try
                        {
                            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
                            _bossLowLatencyActive = true;
                        }
                        catch
                        {
                            // Ignore if runtime disallows mode change
                        }
                    }
                }
            }
            else if (_bossLowLatencyActive)
            {
                RestoreLatencyMode();
                // Perform a quick optimized Gen0/1 collection right after boss fight ends
                GC.Collect(1, GCCollectionMode.Optimized, false);
            }

            if (Main.dedServ || !IsHudCurrentlyVisible)
                return;

            // Update entity counts occasionally (every 15 ticks, only when HUD is visible)
            if (Main.GameUpdateCount % 15 == 0)
            {
                int projs = 0;
                for (int i = 0; i < Main.maxProjectiles; i++)
                    if (Main.projectile[i].active) projs++;
                _activeProjCount = projs;

                int npcs = 0;
                for (int i = 0; i < Main.maxNPCs; i++)
                    if (Main.npc[i].active) npcs++;
                _activeNpcCount = npcs;
            }
        }

        private static void RestoreLatencyMode()
        {
            if (!_bossLowLatencyActive)
                return;
            _bossLowLatencyActive = false;
            try
            {
                GCSettings.LatencyMode = _savedLatencyMode;
            }
            catch
            {
                // Ignore
            }
        }

        public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
        {
            if (Main.dedServ)
                return;

            if (ModpackOptimizer.ToggleHudKeybind != null && ModpackOptimizer.ToggleHudKeybind.JustPressed)
                _hudOverrideActive = !_hudOverrideActive;

            bool showHud = _hudOverrideActive ^ (OptimizerConfig.Instance?.ShowOptimizerHUD ?? false);
            IsHudCurrentlyVisible = showHud;
            if (!showHud)
                return;

            int mouseTextIndex = -1;
            for (int i = 0; i < layers.Count; i++)
            {
                if (layers[i].Name == "Vanilla: Mouse Text")
                {
                    mouseTextIndex = i;
                    break;
                }
            }

            if (mouseTextIndex != -1)
            {
                _cachedHudLayer ??= new LegacyGameInterfaceLayer(
                    "ModpackOptimizer: Performance HUD",
                    DrawHudLayerCallback,
                    InterfaceScaleType.UI);
                layers.Insert(mouseTextIndex, _cachedHudLayer);
            }
        }

        private static bool DrawHudLayerCallback()
        {
            DrawPerformanceHUD();
            return true;
        }

        private static void DrawPerformanceHUD()
        {
            DynamicSpriteFont font = FontAssets.MouseText.Value;
            long now = Stopwatch.GetTimestamp();
            if (_cachedHudText == null || now - _lastHudRefreshTs >= HudRefreshIntervalTicks)
            {
                _lastHudRefreshTs = now;
                double fps = CurrentFPS;
                long memMb = GC.GetTotalMemory(false) / (1024 * 1024);

                _hudSb.Clear();
                _hudSb.Append($"Modpack Optimizer (F8) | Workers: {ParallelEngineSystem.TotalWorkerThreads} | Parallel/tick: {ParallelEngineSystem.LastFrameParallelCalls} | Hooks: {ModpackCompatHooksSystem.ActiveHooksCount}\n");
                _hudSb.Append($"FPS: {fps:F0} ({_smoothedFrameMs:F1}ms) | Upd: {MultiCoreRenderSystem.SmoothedUpdateMs:F2}ms [Plr:{FrameProfilerSystem.SmoothedPlrMs:F1} NPC:{FrameProfilerSystem.SmoothedNpcMs:F1} Prj:{FrameProfilerSystem.SmoothedProjMs:F1} Dst:{FrameProfilerSystem.SmoothedDustMs:F1} Sys:{FrameProfilerSystem.SmoothedSysMs:F1}]\n");
                _hudSb.Append($"Drw: {MultiCoreRenderSystem.SmoothedDrawMs:F2}ms [Mon:{FrameProfilerSystem.SmoothedDrawMonolithsMs:F1} RT:{FrameProfilerSystem.SmoothedDrawRenderTargetsMs:F1} Til:{FrameProfilerSystem.SmoothedDrawTilesMs:F1} BG:{FrameProfilerSystem.SmoothedDrawBgMs:F1} Plr:{FrameProfilerSystem.SmoothedDrawPlayersMs:F1} NPC:{FrameProfilerSystem.SmoothedDrawNpcMs:F1} Prj:{FrameProfilerSystem.SmoothedDrawProjMs:F1} Dst:{FrameProfilerSystem.SmoothedDrawDustMs:F1} FX:{FrameProfilerSystem.SmoothedPostFxMs:F1} UI:{FrameProfilerSystem.SmoothedUiMs:F1} Oth:{FrameProfilerSystem.SmoothedDrawOtherMs:F1}]\n");
                _hudSb.Append($"Mem: {memMb}MB | Alloc: {FrameProfilerSystem.MainThreadAllocMbPerSec:F1}MB/s | GC(0/1/2): {FrameProfilerSystem.Gen0Delta10s}/{FrameProfilerSystem.Gen1Delta10s}/{FrameProfilerSystem.Gen2Delta10s} | SavedPass/s: {MultiCoreRenderSystem.SavedRtPassesPerSec}\n");
                _hudSb.Append($"Dust: {OptimizerHooksSystem.ActiveDustEstimate}/{Main.maxDust} | Proj: {_activeProjCount}/{Main.maxProjectiles} | NPC: {_activeNpcCount}/{Main.maxNPCs} | Culled(L/D/G/T/R): {OptimizerHooksSystem.CulledLightsTotal}/{OptimizerHooksSystem.CulledDustsTotal}/{OptimizerHooksSystem.CulledGoreTotal}/{OptimizerHooksSystem.CulledCombatTextsTotal}/{OptimizerHooksSystem.SkippedRecipeScansTotal}");

                _cachedHudText = _hudSb.ToString();
                _cachedHudSize = font.MeasureString(_cachedHudText) * _hudScale;
            }

            Vector2 pos = new Vector2(18f, Main.screenHeight - 160);
            Rectangle bgRect = new Rectangle((int)pos.X - 8, (int)pos.Y - 6, (int)_cachedHudSize.X + 16, (int)_cachedHudSize.Y + 12);

            Main.spriteBatch.Draw(TextureAssets.MagicPixel.Value, bgRect, _hudBgColor);
            Main.spriteBatch.DrawString(font, _cachedHudText, pos + _shadowOffset, _hudShadowColor, 0f, Vector2.Zero, _hudScale, SpriteEffects.None, 0f);
            Main.spriteBatch.DrawString(font, _cachedHudText, pos, _hudTextColor, 0f, Vector2.Zero, _hudScale, SpriteEffects.None, 0f);
        }
    }
}
