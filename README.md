# Remote Workbench · 远程工作台

远程工作台是一款面向 Windows 11 x64 的 SSH 与 SFTP 桌面客户端。连接服务器后，可以在终端旁查看 Linux 主机的负载，再切到文件工作区编辑配置或传输文件。两边共享已连接的会话，切换时会保留终端输出和文件栏位置。

![SSH 工作区，左侧为服务器列表，中间为 web-01 的终端，右侧显示 CPU、内存、磁盘和网络指标](docs/screenshots/ssh-workspace.png)

## 主要功能

| 功能 | 可以做什么 |
| --- | --- |
| **SSH 终端** | 为多台服务器或同一台服务器打开独立标签页。用 `Ctrl+Shift+P` 搜索常用命令，填入当前终端，修改参数后再按 Enter 执行。 |
| **SFTP 文件** | 在左右两栏分别打开本地目录或远程会话，按名称、时间或大小排序。选中文件按 `F4` 可预览或编辑，按 `Ctrl+S` 写回原位置。 |
| **传输队列** | 在本地与服务器之间传输，也可通过客户端中转到另一台服务器。遇到同名文件时可选覆盖、跳过或保留两份。任务支持暂停、重试和断点续传。 |

## 从两个目录中找出需要传的文件

下面的截图来自本机的两个演示会话。左栏打开 `db-01` 的 `/srv/staging`，右栏打开 `web-01` 的 `/srv/app`。两边都有 `app.toml`，文件列表中可以直接看到它们的大小和修改时间。

![浅色主题的 SFTP 双栏文件管理器，左右分别显示 staging 和 app 目录，右栏选中了 app.toml](docs/screenshots/sftp-workspace.png)

点击右上角 **对比目录**，勾选 **只看差异**。结果显示左侧的 `app.toml` 较新，`deploy.sh` 仅在右侧，`staging.env.example` 仅在左侧。对比范围是当前这一层，依据是名称、类型、大小和修改时间。选中一行，再点击 **复制到左栏** 或 **复制到右栏**，即可加入传输队列。

![目录对比结果，列出 app.toml 的两侧属性及两个单侧文件，底部可选择复制方向](docs/screenshots/directory-compare.png)

传完后打开 **最近传输**，可以按文件名、路径或处理结果搜索最近 500 条记录。如果选择了「保留两份」，这里能查到最终的文件名和完整目标路径。

## 快速开始

**直接使用**　从 [GitHub Releases 下载 Windows x64 版](https://github.com/sunshunzhi/remote-workbench/releases/latest)。选择 MSI 安装包，或将便携 ZIP 完整解压后运行 `RemoteWorkbench.exe`。SSH 终端需要 Microsoft Edge WebView2 Evergreen Runtime。

**从源码运行**　在 Windows 11 x64 上准备 Git、.NET 10 SDK、Node.js（含 npm）及 WebView2，然后执行以下命令。

```powershell
git clone https://github.com/sunshunzhi/remote-workbench.git
cd remote-workbench
npm.cmd ci --ignore-scripts
npm.cmd run vendor
dotnet run --project RemoteWorkbench.csproj
```

1. 在服务器列表点 **添加**，填写主机、SSH 端口和用户名，选择密码或 OpenSSH 私钥认证。
2. 双击连接。首次登录时，与服务器管理员核对弹窗中的 SHA-256 主机指纹。
3. 进入终端后，点 **此服务器的文件** 即可在右栏打开该服务器的目录。

文件编辑支持的编码和大小、同名冲突、断线续传、快捷键与工作区恢复见[使用指南](docs/usage.md)。

## 构建与测试

应用使用 C#、WPF 和 .NET 10，SSH/SFTP 连接由 SSH.NET 提供，终端由 WebView2 承载 xterm.js。

| 在仓库根目录执行 | 用途 |
| --- | --- |
| `dotnet run --project tests/Check.csproj -c Release` | 运行本地回归检查，覆盖文件操作、队列恢复和 WPF 界面交互。先完成上面的 npm 步骤。 |
| `.\scripts\publish.ps1` | 生成自包含的 Windows x64 便携目录。分发时保留整个目录。 |
| `.\scripts\publish.ps1 -Installer` | 额外生成 MSI 安装包。 |

运行本地回归检查后，还可以用 Python 和 Paramiko 验证真实 SSH/SFTP 连接。脚本会启动两台仅监听本机的临时服务，结束后清理测试数据。

```powershell
python -m pip install paramiko==4.0.0
python tests/run-integration.py
```

若要单独验证常用命令面板与 WebView2 终端的交互，可运行 `python tests/run-integration.py --command-ui`。

## 许可证

项目源码按 [MIT 许可证](LICENSE)发布。第三方依赖遵循各自的许可证。

