using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace ModpackOptimizer.Systems
{
    public class MultiplayerNetSystem : ModSystem
    {
        public static long CulledNetPacketsTotal;

        private static readonly int[] _projLastIdentity = new int[Main.maxProjectiles];
        private static readonly uint[] _projLastSyncTick = new uint[Main.maxProjectiles];
        private static readonly byte[] _projBurstAllowCount = new byte[Main.maxProjectiles];

        private static readonly uint[] _npcLastSyncTick = new uint[Main.maxNPCs];
        private static readonly int[] _npcLastType = new int[Main.maxNPCs];

        private static readonly Dictionary<int, uint> _teLastSyncTick = new Dictionary<int, uint>(128);

        // Cached active client indices refreshed once per server tick to avoid 255-slot scans per packet
        private static readonly int[] _activeClientIndices = new int[Main.maxPlayers];
        private static int _activeClientCount;

        private struct TileSquareEntry
        {
            public uint Tick;
            public int A;
            public int B;
            public int C;
            public int D;
            public int E;
        }
        private static readonly TileSquareEntry[] _tileSquareRing = new TileSquareEntry[8];
        private static int _tileSquareRingIdx;

        public override void Load()
        {
            On_NetMessage.SendData += Hook_SendData;
        }

        public override void Unload()
        {
            On_NetMessage.SendData -= Hook_SendData;
            _teLastSyncTick.Clear();
            _activeClientCount = 0;
        }

        public override void OnWorldUnload()
        {
            System.Array.Clear(_projLastIdentity, 0, _projLastIdentity.Length);
            System.Array.Clear(_projLastSyncTick, 0, _projLastSyncTick.Length);
            System.Array.Clear(_projBurstAllowCount, 0, _projBurstAllowCount.Length);
            System.Array.Clear(_npcLastSyncTick, 0, _npcLastSyncTick.Length);
            System.Array.Clear(_npcLastType, 0, _npcLastType.Length);
            System.Array.Clear(_tileSquareRing, 0, _tileSquareRing.Length);
            _tileSquareRingIdx = 0;
            _activeClientCount = 0;
            _teLastSyncTick.Clear();
        }

        public override void PreUpdateEntities()
        {
            if (Main.netMode != NetmodeID.Server)
                return;

            int count = 0;
            for (int c = 0; c < Main.maxPlayers; c++)
            {
                RemoteClient client = Netplay.Clients[c];
                if (client.IsActive && client.State >= 10 && Main.player[c].active)
                    _activeClientIndices[count++] = c;
            }
            _activeClientCount = count;
        }

        private static void Hook_SendData(
            On_NetMessage.orig_SendData orig,
            int msgType,
            int remoteClient,
            int ignoreClient,
            NetworkText text,
            int number,
            float number2,
            float number3,
            float number4,
            int number5,
            int number6,
            int number7)
        {
            if (Main.netMode != NetmodeID.Server || remoteClient != -1)
            {
                orig(msgType, remoteClient, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
                return;
            }

            var cfg = ServerOptimizerConfig.Instance;
            if (cfg == null)
            {
                orig(msgType, remoteClient, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
                return;
            }

            if (msgType == MessageID.SyncProjectile && cfg.EnableProjectileSyncOptimization && (uint)number < Main.maxProjectiles)
            {
                HandleProjectileBroadcast(orig, ignoreClient, text, number, number2, number3, number4, number5, number6, number7, cfg);
                return;
            }

            if (msgType == MessageID.SyncNPC && cfg.EnableNpcSyncOptimization && (uint)number < Main.maxNPCs)
            {
                HandleNpcBroadcast(orig, ignoreClient, text, number, number2, number3, number4, number5, number6, number7, cfg);
                return;
            }

            if (msgType == MessageID.TileEntitySharing && cfg.EnableTileEntitySyncThrottle)
            {
                uint now = Main.GameUpdateCount;
                int minTicks = cfg.TileEntityMinIntervalTicks;
                if (_teLastSyncTick.TryGetValue(number, out uint lastTick) && now - lastTick < (uint)minTicks)
                {
                    CulledNetPacketsTotal++;
                    return;
                }
                if (_teLastSyncTick.Count > 2048)
                    _teLastSyncTick.Clear();
                _teLastSyncTick[number] = now;
            }

            if (msgType == MessageID.TileSquare)
            {
                uint now = Main.GameUpdateCount;
                int b = (int)number2;
                int c = (int)number3;
                int d = (int)number4;
                for (int i = 0; i < _tileSquareRing.Length; i++)
                {
                    ref TileSquareEntry e = ref _tileSquareRing[i];
                    if (e.Tick == now && e.A == number && e.B == b && e.C == c && e.D == d && e.E == number5)
                    {
                        CulledNetPacketsTotal++;
                        return;
                    }
                }
                _tileSquareRing[_tileSquareRingIdx] = new TileSquareEntry { Tick = now, A = number, B = b, C = c, D = d, E = number5 };
                _tileSquareRingIdx = (_tileSquareRingIdx + 1) & (_tileSquareRing.Length - 1);
            }

            orig(msgType, remoteClient, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
        }

        private static void HandleProjectileBroadcast(
            On_NetMessage.orig_SendData orig,
            int ignoreClient,
            NetworkText text,
            int number,
            float number2,
            float number3,
            float number4,
            int number5,
            int number6,
            int number7,
            ServerOptimizerConfig cfg)
        {
            Projectile proj = Main.projectile[number];

            // Always broadcast inactive / killed projectiles to everyone so no ghost projectiles remain
            if (!proj.active || proj.timeLeft <= 0)
            {
                _projLastIdentity[number] = 0;
                _projBurstAllowCount[number] = 0;
                orig(MessageID.SyncProjectile, -1, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
                return;
            }

            uint now = Main.GameUpdateCount;
            bool isNewSpawn = _projLastIdentity[number] != proj.identity;
            if (isNewSpawn)
            {
                _projLastIdentity[number] = proj.identity;
                _projBurstAllowCount[number] = 2; // Allow initial spawn + 1st correction without throttling
                _projLastSyncTick[number] = now;
            }
            else if (_projLastSyncTick[number] == now)
            {
                CulledNetPacketsTotal++;
                return;
            }
            else if (_projBurstAllowCount[number] > 0)
            {
                _projBurstAllowCount[number]--;
                _projLastSyncTick[number] = now;
            }
            else
            {
                int minInterval = cfg.MinProjectileUpdateIntervalTicks;
                if (minInterval > 1 && now - _projLastSyncTick[number] < (uint)minInterval)
                {
                    CulledNetPacketsTotal++;
                    return;
                }
                _projLastSyncTick[number] = now;
            }

            // Global/important or hostile boss projectiles broadcast to all clients;
            // standard ongoing projectiles only sync to clients within ProjectileSyncRadiusPx.
            if (proj.netImportant || (isNewSpawn && proj.hostile))
            {
                orig(MessageID.SyncProjectile, -1, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
                return;
            }

            float radiusSq = (float)cfg.ProjectileSyncRadiusPx * cfg.ProjectileSyncRadiusPx;
            Vector2 center = proj.Center;
            int activeCount = _activeClientCount;
            for (int idx = 0; idx < activeCount; idx++)
            {
                int c = _activeClientIndices[idx];
                if (c == ignoreClient)
                    continue;
                RemoteClient client = Netplay.Clients[c];
                if (!client.IsActive || client.State < 10)
                    continue;
                Player plr = Main.player[c];
                if (!plr.active)
                    continue;

                if (Vector2.DistanceSquared(plr.Center, center) <= radiusSq)
                {
                    orig(MessageID.SyncProjectile, c, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
                }
                else
                {
                    CulledNetPacketsTotal++;
                }
            }
        }

        private static void HandleNpcBroadcast(
            On_NetMessage.orig_SendData orig,
            int ignoreClient,
            NetworkText text,
            int number,
            float number2,
            float number3,
            float number4,
            int number5,
            int number6,
            int number7,
            ServerOptimizerConfig cfg)
        {
            NPC npc = Main.npc[number];

            // Always immediately broadcast spawns, type changes, hits, and deaths
            bool isNewOrDead = !npc.active || npc.life <= 0 || npc.justHit || _npcLastType[number] != npc.type;
            if (isNewOrDead)
            {
                _npcLastType[number] = npc.active ? npc.type : 0;
                _npcLastSyncTick[number] = Main.GameUpdateCount;
                orig(MessageID.SyncNPC, -1, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
                return;
            }

            // Throttle secondary worm segments (body/tail) that follow the head deterministically
            if (npc.realLife >= 0 && npc.realLife != npc.whoAmI)
            {
                uint now = Main.GameUpdateCount;
                int wormInterval = cfg.WormSegmentSyncIntervalTicks;
                if (wormInterval > 1 && now - _npcLastSyncTick[number] < (uint)wormInterval)
                {
                    CulledNetPacketsTotal++;
                    return;
                }
                _npcLastSyncTick[number] = now;
            }

            // Bosses, town NPCs, and netAlways NPCs sync globally (dedup duplicate same-tick Boss SyncNPC);
            // normal enemies sync only within NpcSyncRadiusPx
            if (npc.boss || npc.townNPC || npc.netAlways)
            {
                if (npc.boss)
                {
                    uint now = Main.GameUpdateCount;
                    if (_npcLastSyncTick[number] == now)
                    {
                        CulledNetPacketsTotal++;
                        return;
                    }
                    _npcLastSyncTick[number] = now;
                }
                orig(MessageID.SyncNPC, -1, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
                return;
            }

            float radiusSq = (float)cfg.NpcSyncRadiusPx * cfg.NpcSyncRadiusPx;
            Vector2 center = npc.Center;
            int activeCount = _activeClientCount;
            for (int idx = 0; idx < activeCount; idx++)
            {
                int c = _activeClientIndices[idx];
                if (c == ignoreClient)
                    continue;
                RemoteClient client = Netplay.Clients[c];
                if (!client.IsActive || client.State < 10)
                    continue;
                Player plr = Main.player[c];
                if (!plr.active)
                    continue;

                if (Vector2.DistanceSquared(plr.Center, center) <= radiusSq)
                {
                    orig(MessageID.SyncNPC, c, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
                }
                else
                {
                    CulledNetPacketsTotal++;
                }
            }
        }
    }
}
