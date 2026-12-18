# Modpack Performance Optimizer

面向 **tModLoader 1.4.4** 高负载大型多人/单人整合包（如 Calamity、Infernum、Thorium、SOTS、ContinentOfJourney、Ragnarok 等数十个 Mod 共存环境）的安全性能优化模组。

- **Mod 名称**：Modpack Performance Optimizer
- **作者**：`NOVAHERO233`
- **版本**：`1.2.0`
- **适用端**：`NoSync`（服务端与客户端自动分流、**完全免强制同步**，零 `sortAfter`，绝不改变其他 Mod 加载顺序）

---

## 直接安装使用

仓库根目录已附带编译好的 [`ModpackOptimizer.tmod`](./ModpackOptimizer.tmod)：

1. 下载 `ModpackOptimizer.tmod`。
2. 放入以下任意目录：
   - 全局 Mods 目录：`Documents\My Games\Terraria\tModLoader\Mods\`
   - 或整合包独立 Mods 目录：`Documents\My Games\Terraria\tModLoader\Mods\ModPacks\<整合包名>\Mods\`
3. 在游戏模组列表启用 **Modpack Performance Optimizer**：
   - **客户端**：自动启用纯客户端多核光照、渲染目标优化、零分配文本与 Modpack 空渲染通道消除；**不强制服务端或队友安装**。
   - **独立服务端**：若服务端也放入本 Mod，会自动识别 `Main.dedServ` 并**仅启用服务端稳帧模块**（零网络丢包、零玩法/AI 钩子，不强制客机安装）。
   - **服务端多核 GC 推荐**：建议在服务端启动脚本加上环境变量 `DOTNET_gcServer=1`（Windows：`set DOTNET_gcServer=1`；Linux：`export DOTNET_gcServer=1`）开启 .NET 多核并行 Server GC。

---

## 核心优化模块

| 模块 | 运行端 | 作用说明 |
|---|---|---|
| `Systems/ParallelEngineSystem.cs` | 仅客户端 | 常驻零分配工作窃取线程池，替代 `FastParallel.For` / `HighFPSSupport` 光照扫描的每次任务分配；多线程加速 `LightMap.BlurPass` 与 `LightingEngine.ExportToMiniMap`。 |
| `Systems/MultiCoreRenderSystem.cs` | 仅客户端 | 修复 `Main.RenderWalls` 每帧 `DepthStencilState` 泄漏；高刷插值帧跳过冗余 RT/光照/小地图重算；零分配筛选玩家绘制列表；监听联机图格/液体/油漆包即时刷新 RT。 |
| `Systems/ChatTextOptimizerSystem.cs` | 仅客户端 | 消除原版 `ChatManager` 中未编译 `Regex.Split` 与字符串切分分配，缓存 `GetStringSize`、`MeasureString`、纯文本 `TextSnippet[]`，自定义 Mod 富文本标签原样透传。 |
| `Systems/AssetPathCacheSystem.cs` | 仅客户端 | 缓存 `ModContent.SplitName` 与 `ReLogic.Content.AssetPathHelper.CleanPath`，消除高频 `ModContent.Request<T>` 的字符串分配。 |
| `Systems/OptimizerHooksSystem.cs` | 仅客户端 | 屏幕外粒子/光照/残骸/伤害飘字裁剪与软上限平滑收敛，提升主线程优先级并保持多核 `FastParallel` 开启。 |
| `Systems/ModpackCompatHooksSystem.cs` | 仅客户端 | 仅在 `PostSetupContent` 挂载纯客户端无损渲染优化（Calamity 空 RT/熔岩 RT/MiracleBlight 限流/多变体墙 O(1) 查询、Luminance/Infernum/CalamityHunt/Catalyst/NoxusBoss/Ragnarok 空渲染跳过、Daybreak 图标 RT 节流、SOTS 发光墙体贴图缓存、ContinentOfJourney 晴天叠加跳过、Nitrate 区块卸载崩溃修复、fgpt 快捷键防护与空闲碰撞箱跳过）。**完全不触碰任何 UI 框架与联机玩法逻辑**。 |
| `Systems/OptimizerHUDSystem.cs` | 仅客户端 | 按 `F8` 开关的轻量级性能监控 HUD（4Hz 零分配刷新）与 Boss 战智能 GC 调度。 |
| `Systems/FrameProfilerSystem.cs` | 仅客户端 | 默认 **0 常驻重型 Detour**；仅当在配置中主动开启 `LogPerfToClientLog` 或 `EnableDeepPerModProfiling`（需重载）时才挂载逐阶段/逐 Mod 性能剖析探针。 |
| `Systems/ServerStabilitySystem.cs` | 仅独立服务端 | 自动识别 `Main.dedServ` 启用：进程/主线程优先级提升、Boss 战 `SustainedLowLatency` GC 调度、`ServerGC` 状态检测，以及零钩子 TPS 掉帧雷达（单刻超 `33.3 ms` 时每 10 秒最多在 `server.log` 记录 1 条快照）。**0 网络钩子、0 丢包、0 玩法改动**。 |

---

## 更新日志

### v1.2.0
- 切换为 `side = NoSync` 并移除全部 `sortAfter`（客户端渲染钩子移至 `PostSetupContent()`），绝不扰动任何 Mod 加载顺序、客户端与服务端完全免强制同步。
- 严格端侧隔离：所有客户端系统与 `GlobalProjectile` 均通过 `IsLoadingEnabled => !Main.dedServ` 隔离；新增独立服务端专属 `ServerStabilitySystem`（`IsLoadingEnabled => Main.dedServ`），零网络/玩法钩子实现优先级调度、Boss 战 GC 稳帧与 TPS 掉帧诊断。

### v1.1.0 – v1.1.1
- 移除全部高风险联机丢包（`MultiplayerNetSystem`）、UI/模糊替换（`SilkyUIFramework` / `ImproveGame`）、配方节流与 6 组玩法/AI 钩子，清理 2,086 行死代码。
- 修复 `OptimizerConfig` 重载引用残留；`FrameProfilerSystem` 40+ 个重型探针改为默认不挂载（按需重载开启）。

---

## 从源码构建

1. 安装 **.NET 8 SDK** 与 **Terraria + tModLoader 1.4.4**。
2. 在本目录直接调用 tModLoader 构建：
   ```powershell
   & "D:\SteamLibrary\steamapps\common\tModLoader\dotnet\dotnet.exe" "D:\SteamLibrary\steamapps\common\tModLoader\tModLoader.dll" -build "D:\mod 开发\ModpackOptimizer"
   ```
   （如你的 Steam / tModLoader 不在该盘符，替换为实际 `tModLoader` 安装路径即可。）
