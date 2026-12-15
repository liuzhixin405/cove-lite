# 代号：靶场 — CS 风格网页射击游戏

基于 three.js r147 的第一人称射击（FPS）演示：波次生存、三把武器、爆头判定、真实枪声素材与 PBR 贴图。纯前端实现，无需构建，起一个静态服务器即可玩。

![游戏截图](screenshot.png)

## 运行方式

**推荐：双击 `start.bat`**（需要本机装有 Python 3）。脚本会在 `http://localhost:8765` 启动静态服务器并自动打开浏览器。

也可以手动启动任意静态服务器，例如：

```bash
cd demo/games/shooter-game
python -m http.server 8765
# 浏览器打开 http://localhost:8765/index.html
```

> 注意：直接双击 `index.html`（file:// 协议）时，浏览器会拦截贴图/音效的加载，游戏会自动降级为程序化生成的替代素材——可以玩，但没有完整素材体验。

## 操作

| 按键 | 功能 |
| --- | --- |
| W A S D | 移动 |
| Shift | 冲刺 |
| 空格 | 跳跃 |
| 鼠标 | 瞄准 / 射击 |
| R | 换弹 |
| 1 / 2 / 3 | AK 步枪 / 霰弹枪 / 手枪 |
| Q | 快速换上一把枪 |
| ESC | 暂停（鼠标解锁） |

## 玩法

- 敌人是真人士兵模型（骨骼动画：行走/站立，死亡倒地），按波次刷新，一波比一波多、一波比一波强；清完一波有 3 秒间歇。模型加载失败时（如 file:// 协议）自动降级为方块兵。
- 爆头造成 2.2 倍伤害（命中标记变红）。
- 生命值缓慢自动回复；血量低时屏幕边缘泛红。
- 阵亡后显示坚持波次与击杀数，可一键重开。

## 技术要点

- **渲染**：three.js r147，PCF 软阴影、sRGB 输出、ACES 色调映射；Preetham 天空 + 方向光太阳。
- **武器视图模型**：独立场景第二遍渲染（`autoClear=false` + 清深度），枪不会穿墙。
- **命中判定**：hitscan 射线 + 头部网格区分；弹道曳光、后坐力、扩散准星。
- **敌人 AI**：真人骨骼动画模型（`SkeletonUtils.clone` 克隆 + 独立材质受击闪红），行走/站立动画按距离切换；命中判定用跟随关键骨骼的不可见代理盒（r147 的 `SkinnedMesh.raycast` 不应用骨骼动画）；追击 + 相互分离 + AABB 碰撞，视线射线判定后才开火。
- **音频**：Web Audio 播放真实枪声 wav，加载失败时程序化合成保底音效。
- **贴图**：Poly Haven PBR 贴图（diffuse/normal/roughness），加载失败时用程序化画布贴图保底。

## 素材与致谢

- 枪声：Vincent Sevedge（_opencolloss / OpenGameArt_），CC BY 3.0
- 贴图：Poly Haven（CC0）
- 人物模型：Soldier.glb（three.js 官方示例资源，Mugen87 优化，角色绑定来自 Mixamo；未找到明确的独立授权声明，仅供本项目学习演示使用）
- 引擎：three.js r147（MIT）

## 目录结构

```
shooter-game/
├── index.html          # 页面 + HUD + 菜单
├── start.bat           # 一键启动脚本
├── js/
│   ├── config.js       # 全局配置（武器/敌人/场地参数）
│   ├── audio.js        # 音频管理
│   ├── world.js        # 场景：天空/光照/地面/墙/掩体 + 碰撞
│   ├── player.js       # 指针锁定 FPS 控制器
│   ├── weapon.js       # 武器系统（hitscan/后坐力/换弹）
│   ├── enemies.js      # 敌人 AI、骨骼动画与波次管理
│   ├── hud.js          # HUD 更新
│   └── main.js         # 主循环与状态机
└── assets/
    ├── vendor/         # three.min.js、GLTFLoader.js、SkeletonUtils.js、Sky.js
    ├── models/         # Soldier.glb（真人士兵模型）
    ├── sounds/         # 枪声 wav + 授权说明
    └── textures/       # Poly Haven PBR 贴图
```