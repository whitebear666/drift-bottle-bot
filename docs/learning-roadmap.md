# DriftBottle 学习路线与企业化改造计划

这份文档用于记录 DriftBottle 项目的学习路线。目标不是一口气把项目做大，而是用一个真实的 Telegram 漂流瓶 Bot，逐步练习企业开发里会遇到的工程能力：代码分层、测试、持久化、部署、日志、监控、CI/CD、安全、备份和运维。

## 目标

### 项目目标

- 做一个可长期运行的 Telegram 漂流瓶 Bot。
- 支持发瓶、捞瓶、匿名回复、举报、拉黑、封禁、管理员管理。
- 支持数据持久化，不因重启丢数据。
- 支持稳定部署和可观测运行。
- 后期可以扩展一个简单后台，但不急于一开始做网页后台。

### 学习目标

- 熟悉 .NET 10 LTS 后端项目结构。
- 学习企业常见分层：Domain、Application、Infrastructure、Bot/API。
- 学习单元测试、集成测试和回归测试。
- 学习 GitHub 代码管理和多终端同步。
- 学习 Linux、SSH、systemd、Nginx、Docker、数据库、日志、监控、备份。
- 学习从本地开发到服务器部署的完整链路。

## 准备清单

### 本地电脑

- Git
- Visual Studio 2022 或 JetBrains Rider
- .NET 10 SDK
- PowerShell 7 可选
- 一个 GitHub 账号
- 一个 Telegram Bot Token
- 一个可靠的代码编辑器，例如 VS Code

### 本地小服务器

用于学习和自用，不建议一开始直接暴露公网。

推荐配置：

- CPU：2 核或以上
- 内存：4GB 起步，8GB 更舒服
- 存储：128GB SSD 起步
- 系统：Ubuntu Server 24.04 LTS 或 Debian 12
- 网络：家庭内网即可

适合部署：

- Gitea：自建代码仓库
- Uptime Kuma：服务监控
- PostgreSQL/MySQL/Redis：数据库练习
- Docker：容器化学习
- Nginx：反向代理学习
- Vaultwarden、Immich、Syncthing 等自用服务

### 国外 VPS

用于需要公网或海外网络的服务，比如 Telegram Bot。

推荐配置：

- 1-2 vCPU
- 2GB RAM
- 30GB SSD 以上
- 1 个 IPv4
- Ubuntu 24.04 LTS

购买建议：

- 不急的话等黑五或新年促销。
- 目标价：2GB RAM、30GB+ SSD、年付 15-25 美元比较划算。
- 如果常规购买，RackNerd 2GB 年付约 35.99 美元也可以接受。

### 可暂缓准备

- 域名：Bot 使用 long polling 时不需要域名。
- 网页后台：先用 Telegram 管理员命令替代。
- Kubernetes：当前项目阶段不需要。
- 云数据库：当前阶段 SQLite 或 VPS 上的 PostgreSQL 足够。

## GitHub 同步计划

### 第一步：整理本地仓库

- 确认 `.gitignore` 排除敏感文件和构建产物。
- 不提交 Telegram Bot Token、数据库文件、日志文件。
- 确认项目可以本地通过：

```bash
dotnet test DriftBottle.sln
```

### 第二步：创建 GitHub 仓库

建议仓库名：

```text
drift-bottle-bot
```

仓库可先设为 private，等项目成熟后再考虑 public。

### 第三步：提交当前代码

```bash
git status
git add .
git commit -m "Initial drift bottle bot project"
```

### 第四步：关联远程仓库

```bash
git remote add origin git@github.com:<your-name>/drift-bottle-bot.git
git branch -M main
git push -u origin main
```

### 第五步：多终端学习

在其他电脑或服务器上：

```bash
git clone git@github.com:<your-name>/drift-bottle-bot.git
cd drift-bottle-bot
dotnet test DriftBottle.sln
```

## 阶段路线

### 阶段 1：把核心业务钉稳

目标：让核心规则可测试、可回归。

任务：

- 修复当前编译和测试问题。
- 为 BottleService 增加测试。
- 为 ModerationService 增加测试。
- 为 ConversationService 增加测试。
- 已完成：清理 Bot 回调里的过期 TODO，并将交互入口收敛到命令/回调处理器；后续修改继续以自动化测试覆盖为准。
- 整理 README，写清楚项目是什么、怎么运行、怎么测试。

验收标准：

- `dotnet test DriftBottle.sln` 全部通过。
- 核心规则都有测试覆盖。
- 新改动不靠手动点 Telegram 才能确认。

### 阶段 2：持久化

目标：重启后数据不丢。

实现记录：

- 已接入 SQLite，基础设施层的 `SqliteStore` 实现瓶子、捞取、点赞、用户状态、举报、拉黑、封禁、会话和消息仓储。
- Bot 启动时自动建表；默认数据库为 `src/Bot/data/drift-bottle.db`，可通过 `Database:Path` 修改。
- 数据库用唯一键保证编号、每人每瓶的捞取/点赞，以及每对用户的举报/拉黑不重复。
- 已增加跨新旧 `SqliteStore` 实例的持久化集成测试。

后续学习点：

- 当前使用参数化 SQL 和 `CREATE TABLE IF NOT EXISTS` 初始化；后续可改成 EF Core migrations 学习正式 schema migration。
- 当前消息历史可写入数据库，但还没有读取/分页接口。
- 当前仓储测试仍可使用 InMemory fake，持久化行为由 SQLite 集成测试覆盖。

验收标准：

- Bot 重启后瓶子还在。
- 用户捞瓶额度不丢。
- 举报、拉黑、封禁状态不丢。
- 捞取、点赞、匿名会话和消息可跨数据库连接读取。
- 测试仍然通过。

### 阶段 3：管理员能力

目标：先不做网页后台，也能管理系统。

优先做 Telegram 管理员命令：

- `/admin_recent_bottles` 查看最近瓶子。
- `/admin_bottle_no <bottleNo>` 查看瓶子详情。
- `/admin_delete_bottle <bottleNo>` 删除瓶子。
- `/admin_ban <userId> <days>` 封禁用户。
- `/admin_unban <userId>` 解封用户。
- `/admin_stats <userId>` 查看用户举报/拉黑统计。
- `/admin_reports` 查看最近举报。
- `/admin_bans` 查看封禁列表。

验收标准：

- 只有配置里的管理员 ID 能执行。
- 操作有日志记录。
- 删除和封禁有明确反馈。

### 阶段 4：部署到 Linux

目标：能在服务器上稳定运行。

学习内容：

- SSH 登录服务器。
- 安装 .NET Runtime。
- 配置 Bot Token。
- 使用 systemd 管理服务。
- 查看日志。
- 设置开机自启。

基本部署结构：

```text
/opt/drift-bottle-bot
  app/
  data/
  logs/
```

systemd 目标：

- `systemctl start drift-bottle-bot`
- `systemctl stop drift-bottle-bot`
- `systemctl restart drift-bottle-bot`
- `journalctl -u drift-bottle-bot -f`

### 阶段 5：日志、监控和备份

目标：不是只让程序跑起来，而是知道它是否健康。

任务：

- 结构化日志。
- 关键操作日志：发布、捞瓶、举报、拉黑、封禁、删除。
- Uptime Kuma 监控进程或健康接口。
- 定期备份 SQLite 数据库。
- 备份保存到本地小服务器。

验收标准：

- 程序出错能查日志。
- 数据库有定期备份。
- 服务挂了能被发现。

### 阶段 6：简单 Web 后台

目标：当 Telegram 管理命令不够用时，再做网页后台。

功能：

- 管理员登录。
- 查看瓶子列表。
- 搜索 BottleNo。
- 查看用户详情。
- 删除瓶子。
- 封禁/解封用户。
- 查看举报和拉黑统计。

部署建议：

- 后台部署在国外 VPS 上。
- 使用 Nginx 反向代理。
- 使用 HTTPS。
- 后台路径和登录要做好安全控制。

### 阶段 7：工程化提升

目标：接近企业项目的开发习惯。

任务：

- GitHub Actions 自动运行测试。
- Pull Request 流程。
- 分支策略：main、dev、feature/*。
- 配置化业务规则。
- 错误处理统一化。
- DTO 和业务模型分离。
- 数据库迁移规范。
- 发布脚本。
- 版本号和 Changelog。

## 本地小服务器和国外 VPS 分工

### 本地小服务器

主要用于学习和自用：

- Gitea
- Uptime Kuma
- 数据库练习
- Docker 练习
- 本地测试环境
- 备份服务器
- 日志分析
- 内网工具

### 国外 VPS

主要用于公网和海外网络：

- Telegram Bot 正式环境
- Webhook 或 API
- 简单后台
- Nginx + HTTPS
- 公开 Demo

### 推荐组合

```text
本地电脑：写代码
GitHub：同步代码
本地小服务器：练部署、跑测试环境、做备份
国外 VPS：跑 Telegram Bot 正式环境
```

## 当前优先级

当前阶段：

1. 匿名会话举报、永久拉黑与双端管理已实现，继续用真实 Telegram 账号验收。
2. SQLite 迁移、通知队列、管理登录保护和部署脚本已具备本地测试；按上线 SOP 配置并演练真实 VPS。
3. 深夜海域与接龙瓶已有实现，运营指标须用真实内测数据验证。
4. 盲盒交换默认关闭；完成邀请制人工审核值守、风险审批和双账号演练后才考虑启用。

后续学习：域名与 TLS、监控告警、异地备份恢复、CI 安全检查。
Docker Compose 和 Kubernetes 可作为独立练习，不是当前上线前提。

## 注意事项

- 不要把 Telegram Bot Token 提交到 GitHub。
- 不要把真实数据库文件提交到 GitHub。
- 不要把管理员用户 ID 写死在代码里，放配置里。
- 管理员命令要做权限校验。
- 删除、封禁这类操作最好记录审计日志。
- 服务器上只开放必要端口。
- SSH 禁止弱密码，优先使用密钥登录。

