# 鲸尾帧动画（弹幕「哦鲸鲸思考中…」用）

来源：站点 `gta6-pc-port-dashboard/assets/danmaku-running-whale.png`（APNG，28×28，60 帧 @20fps）。
那份文件本身来自 DeepSeek Harness（MIT），原文与 SHA-256 记在 `LICENSE.txt` 里，**分发时必须一起带走**。

## 我们做了什么

1. `ffmpeg -i danmaku-running-whale.png -vsync 0 whale_%03d.png` 拆成 60 帧。
2. APNG 是**纯黑剪影 + alpha**（站点是拿它当 `mask`、用 `currentColor` 染色）。WinUI 里没有把图片当遮罩染色的轻量通道，
   所以在构建机上一次染好：`ffmpeg -vf "lutrgb=r=208:g=232:b=255"` —— 只改 RGB、保留 alpha，
   得到站点 `ai-blue` 那套的墨色 `#D0E8FF`。
3. 尺寸照站点：`1.5rem` 宽、宽高比 `5 / 4`（按 96 DPI = 24 × 19.2 DIP）。

## 播放

插件里 `DanmakuChip.ThinkingBadge` 用 `DispatcherQueueTimer`（间隔 1000/20 = 50ms）轮换这 60 张图。
**这是唯一的逐帧场景**：素材本身就是逐帧动画，其余一切（进出场、进度）都走 Composition 关键帧。
只在该徽章存在期间跑，收起时停表、把 `Image.Source` 放回第一帧。
