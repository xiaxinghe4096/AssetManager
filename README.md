# 资产管理器（AssetManager）

本地优先的素材/图片资产管理工具：目录结构直接镜像磁盘，用 SQLite 缓存索引与元数据，配合桌面端、命令行、MCP 服务和浏览器采集扩展一起使用。

## 功能概览

### 桌面端（WPF）
- **目录浏览与多视图**：目录树、网格 / 列表视图、面包屑导航、后退前进、排序与缩略图尺寸调节；点击文件夹时在同一列表中统一展示子文件夹及所有子文件夹中的图片（带所属子文件夹提示）。
- **左侧栏**：快速视图、智能文件夹、标签筛选均为可折叠区块，默认折叠把高度留给文件夹目录树，展开 / 折叠状态会被记住。
- **素材管理**：拖拽导入、批量选择（支持鼠标框选与多选整体拖拽到资源管理器或库内文件夹）、重命名、移动、删除（移入 Windows 回收站）、撤销 / 重做、文件夹重命名与删除。
- **元数据**：标签、备注、评分、收藏；左侧标签筛选器支持搜索、多选与 AND / OR 组合。
- **搜索与筛选**：关键词建议与历史、按扩展名 / 大小 / 时间 / 评分 / 标签筛选；按 AI 处理状态、模型、服务商、提示词、主色调、横竖构图、分辨率、时长等筛选；智能文件夹。
- **AI 能力**：可接入线上或本地大模型 API（OpenAI 兼容接口），支持智能命名、智能描述、智能打标签、智能分类，以及十维度中文**提示词反推**（结果保存在提示词框并可复制）；可配置模型是否支持图片识别、推理、上下文与思考强度；被 AI 处理过的素材带 AI 徽标。
- **媒体与检测**：图片 / 视频 / 音频 / 字体预览；基于 dHash 的相似图片查找；导出提示词清单（CSV / JSON）。
- **其他**：元数据导入导出备份、审计日志、浅色 / 深色主题、应用图标。

### 命令行 `amcli`
与桌面端、MCP 共用同一内核，支持 `--root <库根目录>` 与 `--json`：

```text
amcli root [路径]                查看或设置当前库根目录
amcli scan                       重新扫描库并刷新索引
amcli list [相对路径]            列出文件夹内容
amcli search [关键词] [筛选参数] 搜索素材
amcli info <路径>                查看详情、技术信息（EXIF / 时长 / 字体等）
amcli tag / note / rate          维护标签、备注、评分
amcli mkdir / rename / move / delete
amcli thumb <路径> [--size 256]  生成缩略图缓存
amcli prompts <文件.csv|json> [--all] [路径...]
amcli similar <图片路径> [--distance 8] [--scope 文件夹] [--limit 120]
amcli export-meta / import-meta [--merge]
amcli stats / audit
```

`search` 支持 `--ext`、`--tag`、`--tags`、`--min-rating`、`--min-size`、`--max-size`、`--after`、`--before`、`--type`、`--ai-only`、`--no-ai`、`--model`、`--provider`、`--prompt`、`--color`、`--orientation`、`--min-width` / `--max-width`、`--min-height` / `--max-height`、`--min-duration`、`--limit`。运行 `amcli help` 查看完整说明。

### MCP 服务 `asset-manager-mcp`
通过 stdio 提供换行分隔的 JSON-RPC 2.0（Model Context Protocol），让 AI 客户端直接操作素材库。内置工具：

`list_directory`、`search_assets`、`get_asset_info`、`update_metadata`、`create_folder`、`rename_asset`、`move_assets`、`delete_assets`、`get_thumbnail`、`get_library_stats`、`scan_library`、`list_recent_operations`

删除和批量移动默认只返回预演计划，需传入 `confirm=true` 才执行；删除会移入 Windows 回收站。

### 浏览器采集扩展
位于 [`browser-extension/`](browser-extension/)，Manifest V3，兼容 Chrome / Edge：
- 右键单图采集、整页图片筛选采集（弹窗勾选后批量采集）。
- 可见区域截图、框选区域截图（适合无法直接取到图片地址的网页）。
- **Alt + 右键**直接穿透遮罩 / 背景采集当前鼠标下的图片（支持 Shadow DOM、CSS 背景、`::before/::after`、canvas、SVG image、video poster 等，取不到地址时自动回退为截屏裁剪）。
- 扩展把图片 POST 到桌面端在本机启动的采集服务（仅监听 `127.0.0.1`，默认端口 `52719`，默认保存到库内 `浏览器采集` 文件夹，可在桌面端「设置」中修改）。

## 仓库结构

```text
AssetManager.slnx
src/
  AssetManager.Core/   核心内核：扫描索引、元数据、文件操作、缩略图、AI、采集服务等
  AssetManager.App/    WPF 桌面端（AssetManager.App.exe）
  AssetManager.Cli/    命令行（amcli.exe）
  AssetManager.Mcp/    MCP 服务（asset-manager-mcp.exe）
browser-extension/     浏览器采集扩展（Chrome / Edge，Manifest V3）
```

## 下载发行版

前往 [Releases](https://github.com/xiaxinghe4096/AssetManager/releases) 下载：

- **AssetManager-v1.0.4-win-x64-full.zip**：完整打包版（推荐），自包含内置 .NET 运行时，解压即用；一次包含桌面端、命令行、MCP 服务与浏览器扩展。
- 各独立组件也有单独的 zip（框架依赖版，需安装 .NET 11 运行时）：`AssetManager.App-win-x64.zip`、`amcli-win-x64.zip`、`asset-manager-mcp-win-x64.zip`、`browser-extension.zip`。

## 环境要求

- Windows 10 26100 / Windows 11
- .NET 11 SDK（项目目标框架为 `net11.0-windows10.0.26100.0` / `net11.0-windows`）
- Chrome 或 Edge（仅浏览器采集扩展需要）

## 构建与运行

```powershell
# 构建整个解决方案
dotnet build AssetManager.slnx -c Release

# 直接运行桌面端
dotnet run --project src/AssetManager.App/AssetManager.App.csproj -c Release

# 发布各组件
dotnet publish src/AssetManager.App/AssetManager.App.csproj -c Release -o dist/AssetManager.App
dotnet publish src/AssetManager.Cli/AssetManager.Cli.csproj -c Release -o dist/AssetManager.Cli
dotnet publish src/AssetManager.Mcp/AssetManager.Mcp.csproj -c Release -o dist/AssetManager.Mcp
```

发布后的 `dist/AssetManager.App/browser-extension/` 会自带一份扩展目录，安装扩展时可直接选择该文件夹。

## 快速开始

1. 启动桌面端，点击「选择库根目录」，选择一个本地文件夹作为素材库（索引与元数据保存在库内的 `.assetmanager` 目录，不改变原有目录结构）。
2. 命令行设置当前库：
   ```powershell
   amcli root D:\MyAssets
   amcli scan
   amcli search 海报 --ext png,jpg --min-rating 3
   ```
3. 安装浏览器扩展：浏览器打开扩展管理页 → 开启「开发者模式」→「加载已解压的扩展程序」→ 选择 `browser-extension` 目录。确保桌面端保持运行并已启用浏览器采集服务。
4. 在 MCP 客户端中配置 `asset-manager-mcp`（stdio），示例：
   ```json
   {
     "mcpServers": {
       "asset-manager": {
         "command": "D:\\path\\to\\asset-manager-mcp.exe",
         "args": ["--root", "D:\\MyAssets"]
       }
     }
   }
   ```
   未指定 `--root` 时依次使用环境变量 `ASSET_MANAGER_ROOT`、桌面端当前打开的库。

## 配置与数据

- 全局配置：`%APPDATA%\AssetManager\settings.json`（当前库、主题、缩略图、排序、大模型 API、浏览器采集端口 / 文件夹等）。
- 库内数据：`<库根目录>\.assetmanager\`（SQLite 索引数据库、缩略图缓存等）。
- 大模型 API 密钥仅保存在本机配置文件中，请勿提交或分享该文件。

## License

未指定许可证，默认保留所有权利。
