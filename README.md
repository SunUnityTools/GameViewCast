# Game View Cast

本仓库是 Unity 6000.5.7f1 的开发工程。使用 Unity Hub 打开仓库根目录，选择 **Tools → Game View Cast**。源码位于 [Packages/com.sun.game-view-cast](Packages/com.sun.game-view-cast)，使用说明和连接排查见 [插件手册](Packages/com.sun.game-view-cast/README.md)。

Android 客户端位于 [AndroidViewer](AndroidViewer)。客户端与 UPM 包分别构建。手机安装 APK 后可扫码全屏观看。勾选「匹配手机分辨率」和「允许手机触控」，进入 Play 并聚焦 Game，手机点「开启触控」即可试玩。

## 从 GitHub 安装 v1.1.0

在目标工程打开 **Window → Package Manager**，点击 **+ → Install package from git URL**，粘贴下面这一整行并点击 **Install**。本机和其他电脑都用这个地址。

```text
https://github.com/sunlichao123/GameViewCast.git?path=/Packages/com.sun.game-view-cast#v1.1.0
```

[GameViewCast](https://github.com/sunlichao123/GameViewCast) 是私有仓库。请在安装前确认电脑已安装 Git，且 Git 登录的账号有该仓库的读取权限。链接中的 `?path=/Packages/com.sun.game-view-cast` 指向插件目录，`#v1.1.0` 锁定已验证版本。下载安装后，Unity 的 **Tools** 菜单中会出现 **Game View Cast**。

开发联调时也可选择 **Install package from disk** 并打开本地仓库的 `Packages/com.sun.game-view-cast/package.json`。这种方式会直接读取工作区的改动。

## 版本维护

1. 在开发工程的内嵌包中修改源码。保留 Unity 生成的 `.meta` 文件。
2. 在编辑模式下确认手机随 UI 调整更新，再进入 Play 并退出，检查同一页面是否恢复。确认停止投屏后原链接失效。
3. 更新包的 `package.json` 中的 `version` 和 `CHANGELOG.md`，提交后创建新的版本标签并推送。使用方将 Git URL 末尾的标签换成新版本即可升级。不要覆盖已发布的标签。
4. 持续跟踪开发分支可以使用 `#main`。Unity 会锁定解析到的提交，更新时在 Package Manager 里执行 Git 更新或重新安装该地址。

参考 [Unity 6.5 的 Git 依赖说明](https://docs.unity.com/en-us/engine/6000.5/manual/packages-list/upm-git-dependencies/upm-git)。
