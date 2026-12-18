using System;
using System.Diagnostics;
using System.Runtime;
using System.Threading;
using ReLogic.Threading;
using Terraria;
using Terraria.ModLoader;

namespace ModpackOptimizer.Systems
{
    /// <summary>
    /// Dedicated-server-only stability, GC pacing, and TPS spike diagnostic system.
    /// Automatically activates ONLY when running on a dedicated server (Main.dedServ == true).
    /// Installs ZERO network or gameplay hooks so it can never drop packets or desync clients.
    /// </summary>
    public class ServerStabilitySystem : ModSystem
    {
        private const double SpikeLogThresholdMs = 33.3; // Below 30 TPS
        private static readonly long SpikeLogCooldownTs = Stopwatch.Frequency * 10; // At most 1 log / 10s
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        private static bool _priorityBoosted;
        private static bool _bossLowLatencyActive;
        private static GCLatencyMode _savedLatencyMode = GCLatencyMode.Interactive;

        private static long _tickStartTs;
        private static long _lastSpikeLogTs;
        private static int _lastGen0;
        private static int _lastGen1;
        private static int _lastGen2;

        public override bool IsLoadingEnabled(Mod mod) => Main.dedServ;

        public override void Load()
        {
            if (!Main.dedServ)
                return;

            _priorityBoosted = false;
            _bossLowLatencyActive = false;
            _tickStartTs = 0;
            _lastSpikeLogTs = 0;
            _lastGen0 = GC.CollectionCount(0);
            _lastGen1 = GC.CollectionCount(1);
            _lastGen2 = GC.CollectionCount(2);

            try
            {
                Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
                Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
                _priorityBoosted = true;
            }
            catch
            {
                _priorityBoosted = false;
            }

            if (FastParallel.ForceTasksOnCallingThread)
                FastParallel.ForceTasksOnCallingThread = false;

            bool isServerGc = GCSettings.IsServerGC;
            Mod.Logger.Info(
                $"[ModpackOptimizer][Server] Dedicated server stability mode active " +
                $"(Cores={Environment.ProcessorCount}, ServerGC={isServerGc}, PriorityBoost={_priorityBoosted}, BossGCPacing=True, ZeroNetHooks=True).");

            if (!isServerGc)
            {
                Mod.Logger.Info(
                    "[ModpackOptimizer][Server] Tip: Set environment variable DOTNET_gcServer=1 in your server launch script to enable multi-core parallel Server GC.");
            }
        }

        public override void Unload()
        {
            RestoreLatencyMode();
            _tickStartTs = 0;
            _lastSpikeLogTs = 0;
            _priorityBoosted = false;
        }

        public override void OnWorldUnload()
        {
            RestoreLatencyMode();
            _tickStartTs = 0;
        }

        public override void PreUpdateEntities()
        {
            if (!Main.dedServ)
                return;

            _tickStartTs = Stopwatch.GetTimestamp();

            if (FastParallel.ForceTasksOnCallingThread)
                FastParallel.ForceTasksOnCallingThread = false;
        }

        public override void PostUpdateEverything()
        {
            if (!Main.dedServ)
                return;

            // 1. Boss-fight smart GC pacing (zero gameplay/netcode impact)
            bool bossActive = Main.CurrentFrameFlags.AnyActiveBossNPC;
            if (bossActive)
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
                            // Ignore if runtime disallows latency mode change
                        }
                    }
                }
            }
            else if (_bossLowLatencyActive)
            {
                RestoreLatencyMode();
                GC.Collect(1, GCCollectionMode.Optimized, false);
            }

            // 2. Zero-hook server TPS spike logger (only logs when a tick exceeds 33.3ms)
            if (_tickStartTs == 0)
                return;

            long nowTs = Stopwatch.GetTimestamp();
            double tickMs = (nowTs - _tickStartTs) * MsPerTick;
            _tickStartTs = 0;

            if (tickMs >= SpikeLogThresholdMs && (nowTs - _lastSpikeLogTs) >= SpikeLogCooldownTs)
            {
                _lastSpikeLogTs = nowTs;

                int activePlayers = 0;
                for (int i = 0; i < Main.maxPlayers; i++)
                    if (Main.player[i]?.active == true) activePlayers++;

                int activeNpcs = 0;
                for (int i = 0; i < Main.maxNPCs; i++)
                    if (Main.npc[i]?.active == true) activeNpcs++;

                int activeProjs = 0;
                for (int i = 0; i < Main.maxProjectiles; i++)
                    if (Main.projectile[i]?.active == true) activeProjs++;

                int activeItems = 0;
                for (int i = 0; i < Main.maxItems; i++)
                    if (Main.item[i]?.active == true) activeItems++;

                int g0 = GC.CollectionCount(0);
                int g1 = GC.CollectionCount(1);
                int g2 = GC.CollectionCount(2);
                int d0 = g0 - _lastGen0;
                int d1 = g1 - _lastGen1;
                int d2 = g2 - _lastGen2;
                _lastGen0 = g0;
                _lastGen1 = g1;
                _lastGen2 = g2;

                long heapMb = GC.GetTotalMemory(false) / (1024 * 1024);
                double estTps = Math.Min(60.0, 1000.0 / Math.Max(1.0, tickMs));

                Mod.Logger.Info(
                    $"[ModpackOptimizer][Server] Tick spike: {tickMs:F1}ms (TPS~{estTps:F1}) | " +
                    $"Active(Plr:{activePlayers} NPC:{activeNpcs} Proj:{activeProjs} Item:{activeItems}) | " +
                    $"Boss:{bossActive} | Heap:{heapMb}MB | GC(0/1/2):+{d0}/+{d1}/+{d2} | ServerGC:{GCSettings.IsServerGC}");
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
    }
}
