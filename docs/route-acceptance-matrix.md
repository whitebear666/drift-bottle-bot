# 产品路线验收矩阵

本表区分本地实现证据和上线证据。测试通过不代表真实 Telegram 投递、
服务器恢复或增长指标已通过。操作步骤见[生产 SOP](production-release-sop.md)，
签字项见[上线交接](release-handoff.md)。

| 阶段 | 本地核查入口 | 仍需现场验收 |
|---|---|---|
| A 匿名安全 | `ConversationService`、`SqliteStore`、`AdminService`；`ConversationAvailabilityTests`、`SqliteStoreTests` | 双账号回复、举报、永久拉黑后再捞；分别在网页和 Telegram 审核，检查身份不泄露 |
| B 上线安全 | `WebAdminAccounts`、`TurnstileVerifier`、`StorageIsolationPolicy`、`deploy/`、`scripts/`；`WebAdminAccountsTests`、`WebAdminSessionTests`、`LinuxBackupIntegrationTests` | 实际 VPN/IP、HTTPS、验证码、服务权限、异机备份及原生 Linux WAL 恢复、告警送达和在线漏洞审计 |
| C 深夜海域 | `NightSeaPolicy`、`NightSeaService`、`SqliteStore`；`NightSeaPolicyTests`、`NightReminderScanScheduleTests` | 北京时间开闭海、提醒实际送达、严重举报隐藏及管理员恢复；观察深夜占比和捞空率 |
| D 接龙 | `StoryService`、`SqliteStore`、`StoryList`；`StoryDraftVersionTests`、`StoryFormattingTests` | 双账号竞争续写、超时完结与通知、参与者查看及段落举报；观察成熟队列续写率 |
| E 盲盒 | `BlindExchangeService`、`BlindParticipantPortal`、`BlindParticipantPhoto`；`BlindExchangeReadinessTests`、`BlindPhotoPreviewTests`、`BlindPortalHttpTests` | 默认关闭；确认审核排班、本人及成年声明、拒绝及撤回流程，再用邀请双账号验证双方确认后查看 |

## 发布门禁

- 在待发布版本执行 Release 构建、全量测试、`git diff --check` 和三个本地冒烟脚本；记录版本与结果。
- 现场核对数据库与 key ring 持久化及权限，执行加密备份恢复、重启和告警演练。
- 使用真实 Telegram 测试账号验证各阶段；盲盒不得因配置开关为真就跳过人工审核流程。
- 指标需真实内测数据：作者次日回访提升至少 10 个百分点、通知后轨迹打开率至少 30%、
  深夜互动占比至少 25%、夜池捞空率至多 10%、接龙续写率至少 35%。无样本不判达标。
- 本地记录见[验收记录](goal-acceptance.md)。不得把本地隔离测试当成生产验收。

负责人：________ 版本：________ 日期：________
