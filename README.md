# Game View Cast

在 Android 或浏览器实时查看 Unity Game 视图，支持编辑模式和 Play 模式。默认匹配手机窗口像素。安卓端可在手机上切换传输画质，进入 Play 后自动启用单指触控。检查 UI 时选「UI 高清」，静止后会补发无损 PNG。

**[下载 Android 1.3.0 安装包](https://github.com/SunUnityTools/GameViewCast/releases/download/v1.3.0/GameViewCast-1.3.0.apk)**　·　[打开版本发布页](https://github.com/SunUnityTools/GameViewCast/releases/tag/v1.3.0)　·　[使用手册与排查](Packages/com.sun.game-view-cast/README.md)

## 从 GitHub 安装 v1.3.0

在目标工程打开 **Window → Package Manager**，点击 **+ → Install package from git URL**，粘贴下面这一整行并点击 **Install**。已经安装旧版时也可用这个地址升级。

```text
https://github.com/SunUnityTools/GameViewCast.git?path=/Packages/com.sun.game-view-cast#v1.3.0
```

[GameViewCast](https://github.com/SunUnityTools/GameViewCast) 已公开。电脑需安装 Git，无需登录 GitHub 即可导入，安卓安装包也可直接下载。请保留 `?path=/Packages/com.sun.game-view-cast` 和 `#v1.3.0`。安装后打开 **Tools → Game View Cast**。

## 扫一次码，以后自动连接

1. 手机和电脑接入同一可信局域网。在 Unity 点 **开始投屏 → 绑定手机**。
2. 用新版 App 的 **扫码连接** 扫描绑定码。若只扫最初的临时观看码，下次仍需扫码。
3. 以后在 Unity 开启投屏，打开 App 即可自动连接。本机同用户、同端口可跨工程复用。在 Unity 点 **解绑** 即可撤销。

## 在手机上切换画质

默认使用 **流畅**。点画面右上角的 **画质**，试玩时可选 **极速**（长边 960 px，最高 60 fps），看小字时选 **UI 高清**。手机会记住选择。切档只改变传输画质，Game 仍按手机尺寸布局。

**允许手机触控** 和 **匹配手机分辨率** 默认开启。工程需启用 Unity Input System，进入 Play 并聚焦 Game 后即可操作。触控时按一次系统返回键调出工具栏，调完画质点 **开启触控**。编辑模式和浏览器始终只读。

请优先绑定手机。有绑定时仅绑定手机可操作。未绑定时，持有临时链接的安卓客户端也可在 Play 时操作。只在可信局域网开启投屏。

## 开发工程

使用 Unity Hub 打开仓库根目录，编辑器版本为 6000.5.7f1。插件源码在 [Packages/com.sun.game-view-cast](Packages/com.sun.game-view-cast)，客户端源码和打包方式在 [AndroidViewer](AndroidViewer)。开发联调时也可从 **Install package from disk** 选择插件目录中的 `package.json`。

## 版本维护

1. 在开发工程的内嵌包中修改源码。保留 Unity 生成的 `.meta` 文件。
2. 在编辑模式下确认手机随 UI 调整更新，再进入 Play 并退出，检查同一页面是否恢复。确认停止投屏后原链接失效。
3. 更新包的 `package.json` 中的 `version` 和 `CHANGELOG.md`，提交后创建新的版本标签并推送。使用方将 Git URL 末尾的标签换成新版本即可升级。不要覆盖已发布的标签。
4. 持续跟踪开发分支可以使用 `#main`。Unity 会锁定解析到的提交，更新时在 Package Manager 里执行 Git 更新或重新安装该地址。

参考 [Unity 6.5 的 Git 依赖说明](https://docs.unity.com/en-us/engine/6000.5/manual/packages-list/upm-git-dependencies/upm-git)。
