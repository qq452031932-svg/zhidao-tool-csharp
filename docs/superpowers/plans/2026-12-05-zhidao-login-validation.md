# 百度知道登录状态复核 Implementation Plan

**Goal:** 批量业务接口无法判断 CK 时，依据百度知道官网自身的登录状态识别账号在线或未登录。

**Architecture:** 保留主接口已确认的有效/失效结果；仅在无法确认时额外只读访问一次知道首页，解析官方 F.context('user')。只有明确登录标记及账号字段存在才判可用，明确未登录且账号字段为空才判失效；网络、验证码、异常响应继续未知。100005 本身不构成登录证据。

**Tech Stack:** .NET 8 / WPF / HttpClient / System.Text.Json / xUnit。

用户已同意上一轮提出的官网交叉验证方案，并进一步要求以百度知道自身是否在线为准。按根交接：先备份，测试后交付本机测试；不提交、不改版本、不制作发布包。

## 文件及步骤

- [x] 阅读 D:/hong-2/HANDOFF.md，确认开发仓库 D:/hong-2/dakazhandian 工作区干净。
- [x] 原源码和测试备份到 D:/hong-2/.recovery/20261205-zhidao-login-check。
- [x] 在 tests/BaiduBatchTransfer.App.Tests/Features/ZhidaoCookieValidatorTests.cs 增加合成响应回归：100005+官网登录、明确未登录、未知/矛盾字段、异常网页、主接口已确认不回退、取消、失败、响应超过64KiB及读取上限。
- [x] 用定向测试先验证新增场景失败，证明原缺陷。
- [x] 修改 src/BaiduBatchTransfer.App/Features/Collect/ZhidaoCookieValidator.cs，增加官网复核和独立有界读取，避免64KiB主接口限制影响网页；保留直连、禁重定向、超时、取消和敏感数据不输出约定。
- [x] 运行验证器与账号/采集相关测试，检查差异；独立复核误判及凭据泄漏风险。
- [x] 构建隔离的本机测试入口，交付用户实机验证。记录实际测试结果及未完成事项。

定向命令：`dotnet test tests/BaiduBatchTransfer.App.Tests/BaiduBatchTransfer.App.Tests.csproj --artifacts-path .artifacts/ck-login-check-20261205 --filter FullyQualifiedName~ZhidaoCookieValidatorTests --verbosity minimal`

不使用真实CK作为测试样本，不保存真实官网响应，不修改账号存储或Python采集逻辑。

## 验证结果（2026-12-05）

- 旧实现红灯：验证器57项中15项失败、42项通过；失败符合缺少官网回退的预期。
- 修复后：验证器57/57通过；知道账号与采集相关测试177/177通过。没有运行或声称全量测试通过。
- 构建：Debug本机测试程序，VersionPrefix沿用1.1.15，0警告、0错误；未制作发布包或线上更新。
- 本机16:30点击「验证全部」：账号1通过官网复核显示可用；账号2此次主接口正常返回，显示可用（无批量发布权限，采集不依赖此权限）。汇总：可用2、已失效0、暂时无法验证0。
- 当前测试入口：D:/hong-2/dakazhandian/.artifacts/ck-login-check-20261205/bin/BaiduBatchTransfer.App/debug/知道综合工具.exe，已打开并停在知道采集页，未启动采集。
- 待用户实机确认体验后再讨论提交。未提交、未推送、未改发布版本，原发布包保持不变。

测试覆盖官网明确登录/未登录、缺失及矛盾字段、验证码和异常正文、网络/超时、调用方取消及响应头后取消、无Content-Length的流大小上限。独立复核未发现本次修复的阻断问题；未来官网用户上下文结构变化仍可能返回无法验证，需要维护解析规则。

## 发布接续（2026-12-05）

用户已确认版本v1.1.16，并明确允许提交本次修复、测试及发布准备，立即推送GitHub备份后打包。正式包必须保留生产授权参数、签名及时间戳，交付后由用户自行上传发布。
