# Seiko

[English](README.md) | [简体中文](README.zh_hans.md)

[![CI](https://github.com/Hosihikari/Seiko/actions/workflows/ci.yml/badge.svg)](https://github.com/Hosihikari/Seiko/actions/workflows/ci.yml)

Seiko 是星光旗下的基于包的环境管理器：任何项目都可以用它分发 sei。它只声明式地部署文件：Seiko 不执行包代码——没有安装脚本或生命周期钩子——`sk` 也不修改 `PATH`、shell 配置或系统服务。**Seiko** 是产品名，`sei`（星）是单位名——一个包就是一个 sei，英文单复数都写作 `sei`。CLI 命令是 `sk`，即 Seiko 的缩写。

## 安装

Linux 和 macOS（`install.sh`）：

```bash
curl -fsSL https://github.com/Hosihikari/Seiko/releases/latest/download/install.sh | sh
```

`install.sh` 的选项写在 `sh -s --` 之后，例如：

```bash
curl -fsSL https://github.com/Hosihikari/Seiko/releases/latest/download/install.sh \
  | sh -s -- --version vX.Y.Z --dir /path/to/bin --modify-path --dry-run
```

Windows PowerShell（`install.ps1`）：

```powershell
irm https://github.com/Hosihikari/Seiko/releases/latest/download/install.ps1 | iex
```

`install.ps1` 使用 PowerShell 参数：`-Version vX.Y.Z`、`-Dir <path>`、`-ModifyPath` 与 `-DryRun`。需要传参时，把脚本作为 script block 调用：

```powershell
$installer = irm https://github.com/Hosihikari/Seiko/releases/latest/download/install.ps1
& ([scriptblock]::Create($installer)) -Version vX.Y.Z -Dir C:\Tools\Seiko\bin -ModifyPath -DryRun
```

安装器选择最新稳定版，用 `SHA256SUMS` 校验，把 `sk` 与 `seiko-mcp` 装到 `~/.local/bin`（Unix）或 `%LOCALAPPDATA%\Seiko\bin`（Windows）。默认不改 `PATH`；Unix 传 `--modify-path`、PowerShell 传 `-ModifyPath` 才会追加。`--version <tag>` / `-Version <tag>` 钉版本，`--dir <path>` / `-Dir <path>` 换目录，`--dry-run` / `-DryRun` 只解析并打印版本、目标路径与校验和，不下载归档也不安装。两个脚本还支持 `--base-url <url>` / `-BaseUrl <url>`（高级用法，必须同时指定版本）。

支持的目标：`win-x64`、`win-arm64`、`win-x86`、`linux-x64`、`linux-arm64`、`linux-arm`、`linux-musl-x64`、`linux-musl-arm64`、`osx-x64`、`osx-arm64`。其中 `win-x86`、`linux-arm` 与 `osx-x64` 为尽力构建目标：对应构建失败时，发布可能不包含该 RID 的资产。glibc 版本要求 Ubuntu 22.04 及以上；musl 版本提供 x64 与 arm64。二进制未做代码签名，浏览器手动下载可能触发 Gatekeeper 或 SmartScreen 警告；安装脚本直接使用 Release 资产。

校验下载的归档：

```bash
gh attestation verify 'sk-<version>-linux-x64.tar.gz' --repo Hosihikari/Seiko
sha256sum -c SHA256SUMS --ignore-missing
```

升级即重跑安装器；卸载删除 `sk` 与 `seiko-mcp`（Windows 为 `.exe`），如曾加入 PATH 再删除对应目录。

## 快速开始

```bash
sk init            # 写入带默认源的 seiko.conf
sk add <name>      # 添加直接声明并同步
sk list            # 对比实际安装与锁定结果
```

## 命令

### 项目与部署

| 命令                                            | 说明                                                                                                                                                                                    |
| ----------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `sk init`                                       | 原子写入最小 `seiko.conf`，包含必填 `schemaVersion` 与默认源 `official`；可保留、删除或替换它，也可同时配置多个源（包括自建源）。                                                       |
| `sk sync [--frozen \| --locked]`                | 读 `seiko.conf`，从配置的静态索引（本地或 HTTPS）解析 sei，按 `rid` 与构件前置条件选构件并校验 SHA-256，部署到安装根，写 `seiko.lock`，并显示解析到的安装根。`sk install` 是别名。 |
| `sk add <name>[@range]... [--remove <name>]...` | 在同一事务里修改直接声明并同步。不带范围写入 `[版本, 下一主版本)`（`0.y.z` 为下一小版本）；重复 `add A` 在现有范围内重新解析 A。                                                        |
| `sk add <path>`                                 | 改为安装本地 `.sei` 文件；见[本地 `.sei` 文件](#本地-sei-文件)。                                                                                                                        |
| `sk remove <name> [--purge]`                    | 移除直接声明并同步。`--purge` 把 `config/seiko/<name>.conf` 与 `data/seiko/<name>/` 移入事务 trash，提交后删除；默认保留 config/data。                                                  |
| `sk update [name] [--latest]`                   | 在同一事务里更新直接声明并同步；`--no-sync` 只更新声明与完整锁，不部署。                                                                                                                                             |
| `sk lock [--rid <rid>]... [--universal] [--regenerate]` | 求解完整覆盖范围并写入 `seiko.lock`，不部署也不创建代际；`--check` 只校验不写，`--dry-run` 预览锁变化。                                                                                                       |
| `sk rollback [--to <n>] [--allow-rid-change]`   | 从存储恢复某一代的配置、完整 v3 锁、实际部署 RID 与部署；跨 RID 回滚必须传 `--allow-rid-change`；目标代缺失的构件会重新下载。                                                                                          |

### 查看

| 命令                | 说明                                                                                                                                                               |
| ------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `sk list`           | 同时展示实际安装结果与锁定结果（`--installed`、`--locked`，或 `--all-platforms` 按平台切片查询）。                                                                  |
| `sk info <name>`    | 显示版本、依赖与构件数。                                                                                                                                           |
| `sk why <name>`     | 显示当前平台切片的依赖链（支持 `--rid <rid>` 与 `--all-platforms`；相同图合并展示，分叉图分别展示）。                                                               |
| `sk tree`           | 显示当前平台切片的依赖图（支持 `--rid <rid>` 与 `--all-platforms`；禁止跨平台依赖并集）。                                                                          |
| `sk search <term>`  | 在配置的索引里搜索 sei 名。                                                                                                                                        |
| `sk outdated`       | 显示当前平台的范围内、整体与最新可安装版本（支持 `--rid <rid>` 与 `--all-platforms`；各平台独立判断可安装版本）。                                                   |
| `sk audit [--rid <rid> \| --installed]` | 默认审计全部锁定平台；相同来源、包名与版本合并展示并标明受影响平台范围；无法取得安全信息时报告未知。                                                              |

### 源与配置

| 命令                          | 说明                                                                                                                                                                                                                                                                                                     |
| ----------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `sk source add\|remove\|list` | 管理源。`add` 可重复 `--token-host` 与 `--mirror <url>`（mirrors 仅新建时指定）；本地索引路径在写配置前先检查存在，http(s) 索引不探测，`add` 保持离线。`remove` 删除整个源及其镜像；已有源改镜像用手改 `seiko.conf` 或先删后加。`list --json` 含 `mirrors`，人类列为 `ID\tINDEX\tMIRRORS\tTOKEN HOSTS`。 |
| `sk source status [id]`       | 探测该源每个位置并输出 `selected` 与逐位置结果；任一位置可用即退出 0。                                                                                                                                                                                                                                   |
| `sk config get\|set rid`      | 读写平台覆盖。                                                                                                                                                                                                                                                                                           |

### 索引、缓存与健康

| 命令                                                    | 说明                                                                                                                                                                                                              |
| ------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `sk index verify [path] [--check-artifacts] [--strict]` | 校验索引目录的 schema、名称、版本、构件 URL 与 SHA-256。`--check-artifacts` 还会下载构件并校验字节与根级 `sei.json`；加 `--offline` 时仍校验本地构件，远端构件不联网而报为离线缺口；`--strict` 把警告也视为失败。 |
| `sk cache status\|verify\|clean`                        | 查看存储、校验构件，或清理所有已注册安装根当前锁与保留的回滚代都未引用的构件。同步与回滚会重新下载摘要元数据或载荷缺失、损坏的构件。                                                                              |
| `sk doctor [--clean] [--strict]`                        | 检查整份 v3 锁、当前代际快照、受管理文件、直接声明、平台覆盖、实际部署与操作 RID 差异、存储与残留下载；把“锁已更新但未部署”和“已生成锁但从未部署”记为 info。默认仅 error 失败，`--strict` 同时把 warning 视为失败。`sk check` 是它的只读形式。 |
| `sk completion bash\|zsh\|fish\|powershell`             | 打印补全脚本，调用 `sk "[suggest]"`。                                                                                                                                                                             |

## 行为

### 本地 `.sei` 文件

传给 `sk add` 的参数带路径分隔符、以 `.sei` 结尾、或存在同名文件时，按路径处理（源里也有同名 sei 时写 `./x.sei` 区分）。该文件可以是 tar 或 zip 构件，按字节识别。

路径以相对安装根的形式写入声明与锁（允许 `./` 与 `../`；绝对路径与 `file:` URL 一律拒绝），文件先复制为 `<store>/origin/<name>-<sha>.sei` 快照。不带路径的 `sk add <name>` 会清掉该声明；版本号不变而字节变化按 `checksum` 报错。同步输出、`--dry-run`、`sk info` 与 JSON 信封会把这类条目标成 `origin` 且未经索引校验，因为没有比对过任何索引条目。`--offline` 只接受路径，不接受名字。

### 关系与解析

关系分四类：`dependencies`（安装并保活）、`prerequisites`（必须存在、不自动加入、参与构件选择）、`optionalPeers`（存在时必须匹配）、`conflicts`。版本级与构件级作用域都生效，解析会同时回溯版本与构件。

常用选项与模式：

- `--dry-run` 分别输出结构化的 `lockChanges`（含覆盖范围变化与所有锁平台）和当前部署平台的 `deploymentChanges`，以及被阻塞项；不下载载荷、不写配置/锁/部署。
- `--diagnostics` 展开关系与约束来源。
- `--offline` 只使用锁、存储与缓存索引元数据。
- `sync`、`add`、`update` 可传 `--latest-installable`，跳过没有匹配当前依赖图构件的版本；默认仍选最高版本。
- `--adopt` 保留现有或被编辑的文件并记录为已接管；`--force` 覆盖它们。两者都处理未受管路径与已修改的受管文件；默认情况下，已修改的受管文件会在部署前阻止。
- v3 锁为每个平台类保存完整解，并按 `rid`/`Other` 切片。`sk sync --frozen` 按当前切片回放，不重新解析；声明的直接集合必须与锁中的直接条目一致，配置的 `rid` 必须被锁覆盖。`--locked` 对当前平台重新求解并校验与该切片一致，不一致即失败。回放模式都不重写锁；`sk install` 是 `sk sync` 的别名。
- `add`、`remove`、`update` 在所有覆盖平台求解并原子部署配置平台；`--no-sync` 只原子更新声明与完整锁，不下载部署载荷、不创建代际。
- `sk lock` 只求解并写完整锁；在下一次同步前，锁可以领先于实际部署。

### 源与认证

源可以是本地路径或 http(s) 索引；本地源可以写成目录，由目录内的 `index.json` 作索引。默认索引是 `https://raw.githubusercontent.com/Hosihikari/SeiIndex/main/index.json`，它只是 `sk init` 写入的便利默认值，并不是唯一来源；可以同时配置多个源，解析按声明顺序进行。任何同布局的静态 HTTPS 索引或本地目录都可以作为源，也支持自建或私有源。HTTP(S) 源还可以配置同源 `mirrors`：每个命令按主索引与镜像的声明顺序尝试，选中第一个给出有效根 `index.json` 的位置并保持不变，相对构件 URL 按该位置解析。`--offline` 同样选择第一个有有效缓存根索引的位置。每个位置使用自己 host 的 token。

私有源用按主机名派生的 bearer token：设置 `SEIKO_TOKEN_<HOST>`，ASCII 字母与数字转大写，其余字符的每个 UTF-8 字节写成 `_XX`，例如 `packages.example.com` 对应 `SEIKO_TOKEN_PACKAGES_2EEXAMPLE_2ECOM`。token 只通过 HTTPS 发给索引主机或该源 `tokenHosts` 中列出的主机；项目配置不能指定任意环境变量。

### 下载、缓存与离线

下载使用全局 HTTP 请求预算（`--jobs`，默认 4）、带退避的重试、大文件 Range 分块、`--proxy`，中断后可从 `<store>/.partial` 跨进程续传。索引元数据缓存在 `<store>/.metadata` 供离线使用。

每个选定版本都会与其他源中适用条件相同的构件交叉核对摘要；`origin` 条目的字节由用户自己选定，因此不做这项交叉核对。

### 存储与部署

- `sk sync` 按字节把构件识别为 tar（未压缩，或用 deflate、zlib、gzip、Brotli 压缩）或 zip（Stored、Deflate、Deflate64），解包到内容寻址存储，再部署到安装根。
- 本地状态（`schemaVersion: 4`）记录当前实际部署的代际与实际部署 `rid`；`config.rid` 是下一次操作期望的平台。实际安装结果由当前状态、实际 RID 与该代际的完整 v3 锁快照推导，绝不使用项目当前锁（`sk lock` 或 `--no-sync` 后项目锁可以领先于部署）。查询会并列展示两侧（尚未部署时省略 `installedRid`）。
- 载荷文件按文件系统能力部署：优先 reflink（APFS、btrfs、XFS），否则同卷硬链接，最后复制。存储为每个文件记录 SHA-256，损坏的缓存构件会重新下载，`sk cache verify` 也会校验载荷。硬链接的载荷文件不能原地编辑，否则会同时改到存储。
- Unix 模式只允许 `0000–0777`：setuid、setgid、sticky 会被部署与 `sk index verify` 拒绝。解包上限为 100,000 条目、单文件 1 GiB、总计 4 GiB；构件输入（无论下载还是复制 origin 文件）同样上限 4 GiB。
- 载荷路径在忽略大小写与 Unicode 规范化后必须唯一。同时写入 `A.txt`/`a.txt` 或同一名字的 NFC/NFD 形式的部署会被拒绝，保证安装根在大小写敏感、不敏感与 Unicode 规范化卷上行为一致。

### 无副作用

Seiko 只管理安装根与共享内容寻址存储中的文件，不接管宿主环境：安装、升级和卸载 sei 都不执行包代码——没有安装脚本或生命周期钩子，`modes` 只设置文件权限——`sk` 也不修改 `PATH`、shell 配置或系统服务。Seiko 的状态放在安装根（声明、锁、本地状态与部署文件）和存储中；`sk init` 只写最小 `seiko.conf`，`--dry-run` 不下载载荷也不写配置、锁或部署，变更以事务提交并可预览、回滚。

### 输出与诊断

- `--json` 输出 `{schemaVersion, command, data}` 信封；错误也使用同一信封并带错误码。退出码 0 成功、1 领域错误、2 用法错误；带阻塞项的 dry-run 仍退出 0。
- 按平台范围输出的结果在单平台下带 `platform: {mode, rid, installedRid?}`，在聚合或全平台输出下带 `platform: {mode}`。仅在存在实际部署平台时输出 `installedRid`。
- `list`、`outdated`、`tree` 返回 `packages` 与 `diagnostics`；使用 `--all-platforms` 时包数组改为 `targets: [{rid, packages}]` 与 `other: {packages}`，其中 `tree` 条目是带 `children` 的嵌套节点。`why` 返回 `chains` 而非 `packages`（`--all-platforms` 时为 `targets: [{rid, chains}]` 与 `other: {chains}`）；`audit` 返回 `findings` 与 `unknown`（每项列出受影响的 `platforms`）及 `diagnostics`。`info` 与 `search` 返回包元数据，不带平台上下文。
- dry-run 预览（`sync`、`add`、`remove`、`update` 加 `--dry-run`）返回 `platform`、`lockChanges`、`deploymentChanges`、`blocked`、`warnings` 与外部字段，仅在请求时返回 `diagnostics`，且不含 `packages`；`lock` 操作返回 `written`、`changed`、`lockChanges`、`deploymentChanges`、`platform`、`warnings` 与 `offlineCacheBased`；`rollback --dry-run` 返回 `platform`、`lockChanges`、`deploymentChanges` 以及回滚配置/文件列表。已完成的 `sync`/`add`/`remove`/`update` 结果带 `platform`、`packages` 与按需的 `diagnostics`。MCP 工具直接返回相同的结果字段（不带 CLI 信封），原始 `lock` 工具返回完整 v3 文档。
- `sk doctor`/`sk check` 的 finding 级别：锁/代际/受管理文件损坏为 error；声明不满足、当前操作平台未覆盖、实际部署与操作 RID 不一致为 warning；锁已更新未部署、已生成锁但从未部署为 info。默认不联网、不重新求解。
- `-v/--verbose` 输出调试日志与展开堆栈；`-q/--quiet` 静默进度与日志输出。进度条只在交互式 stdout 显示。

## MCP server

`seiko-mcp` 通过 stdio 暴露与 CLI 对等的全部操作。默认只读；带 `--allow-mutations` 启动才会注册变更工具（`sync`、`rollback`、`add`、`remove`、`update`、源/配置/缓存修改）。变更工具接受 `dryRun`（返回预期结果，不写入或删除）与 `offline`；`add`、`remove`、`update`、`sync` 另接受 `adopt` 与 `force`。每个变更调用仍需显式传入 `root`；`--root <path>` 设置默认安装根，缺省为当前目录。`--allowed-root` 与 `--allowed-store` 可选限制变更路径；`--audit-log <path>` 每次调用追加一行 JSON（工具、root、参数、结果、截断后的输出），不含凭据。

Claude Code：

```bash
claude mcp add seiko -- seiko-mcp --root /path/to/project
```

Claude Desktop（`claude_desktop_config.json`）：

```json
{
    "mcpServers": {
        "seiko": {
            "command": "seiko-mcp",
            "args": ["--root", "/path/to/project"]
        }
    }
}
```

在 `args` 中加入 `"--allow-mutations"` 可启用变更工具。`seiko-mcp --help` 列出选项，`seiko-mcp --version` 打印构建版本。

## 升级到锁格式 v3

根锁文件名为 `seiko.lock`（内容仍为 JSON）。v0.5.x 及更早留下的 `seiko.lock.json` 不读取、不迁移、也不被覆盖，可以留在原地。v2 锁格式直接淘汰，不提供自动迁移或降级工具；v3 客户端会拒绝读取 v2 schema。需显式重建锁：

```bash
sk lock --regenerate
sk sync
```

已有部署状态（`schemaVersion: 3`）及其文件归属、摘要、接管文件与保留标记会保留，并在首次成功执行 v3 同步时升级为 `schemaVersion: 4`，同时写入实际部署 RID 并建立新的可回滚代际。升级前建立的旧代际不可回滚。内容寻址缓存继续有效。

## 默认源

默认静态索引维护在 [Hosihikari/SeiIndex](https://github.com/Hosihikari/SeiIndex)。`sk init` 默认把它写成源 `official`；这只是便利默认值，不是唯一来源，也不排斥其他源。你可以保留、删除或替换它，也可以同时添加多个源；Seiko 不依赖这个仓库，任何同布局的静态 HTTPS 索引或本地目录都可以作为源，支持自建或自托管源，私有源使用同一套机制。

## 构建与测试

```bash
dotnet build Seiko.slnx
dotnet test tests/Seiko.Tests/Seiko.Tests.csproj
dotnet publish src/CommandLine/Seiko.CommandLine.csproj -c Release -r win-x64 -p:PublishAot=true
dotnet publish src/McpServer/Seiko.McpServer.csproj -c Release -r win-x64 -p:PublishAot=true
```

## 布局

- `src/Seiko`：模型、配置、源、解析、存储、部署、锁。
- `src/CommandLine`：命令行。
- `src/McpServer`：stdio 上的 MCP server。
- `tests/Seiko.Tests`：fixture 与 sync 测试。

## 许可证

GPL-3.0-or-later，见 [LICENSE.md](LICENSE.md)。
