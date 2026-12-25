# Game View Cast

本仓库是 Unity 6000.5.7f1 的开发工程。使用 Unity Hub 打开仓库根目录，选择 **Tools → Game View Cast**。源码位于 [Packages/com.sun.game-view-cast](Packages/com.sun.game-view-cast)，使用说明和连接排查见 [插件手册](Packages/com.sun.game-view-cast/README.md)。

Android 客户端位于 [AndroidViewer](AndroidViewer)。客户端与 UPM 包分别构建。手机安装 APK 后可扫码全屏观看。勾选「匹配手机分辨率」和「允许手机触控」，进入 Play 并聚焦 Game，手机点「开启触控」即可试玩。

## 其他工程如何安装

在目标工程打开 **Window → Package Manager**，点击左上角的 **+ → Install package from git URL**。请确认系统已安装 Git，且 Unity 能从 PATH 找到 Git。

本机工程可直接使用下方地址。仓库移动后需同步修改地址。

```text
git+file:///G:/UnityPakcage/GameViewCast?path=/Packages/com.sun.game-view-cast#v1.1.0
```

也可以选择 **Install package from disk**，选中本仓库中的 `Packages/com.sun.game-view-cast/package.json`。磁盘方式直接引用工作区，适合联调未提交的改动。

## 共享给其他电脑

先在自己的 Git 服务上创建空仓库，在此开发工程的根目录设置远端并推送。将下方占位地址换成实际地址。

```powershell
git remote add origin "https://<Git主机>/<用户或组织>/GameViewCast.git"
git push -u origin main
git push origin v1.1.0
```

在 Package Manager 中使用完整地址，保留子目录和版本部分。

```text
https://<Git主机>/<用户或组织>/GameViewCast.git?path=/Packages/com.sun.game-view-cast#v1.1.0
```

UPM 使用 `?path=/Packages/com.sun.game-view-cast` 选择插件，`#` 后填写标签、分支或提交。其他项目只会导入该包，无须复制开发工程的 Assets 和 ProjectSettings。私有仓库需要为使用方配置 Git 读取权限。

## 版本维护

1. 在开发工程的内嵌包中修改源码。保留 Unity 生成的 `.meta` 文件。
2. 在编辑模式下确认手机随 UI 调整更新，再进入 Play 并退出，检查同一页面是否恢复。确认停止投屏后原链接失效。
3. 更新包的 `package.json` 中的 `version` 和 `CHANGELOG.md`，提交后创建新的版本标签并推送。使用方将 Git URL 末尾的标签换成新版本即可升级。不要覆盖已发布的标签。
4. 持续跟踪开发分支可以使用 `#main`。Unity 会锁定解析到的提交，更新时在 Package Manager 里执行 Git 更新或重新安装该地址。

参考 [Unity 6.5 的 Git 依赖说明](https://docs.unity.com/en-us/engine/6000.5/manual/packages-list/upm-git-dependencies/upm-git)。
