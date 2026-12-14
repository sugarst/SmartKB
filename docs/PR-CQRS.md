# refactor(cqrs): 在 28 个管理端点引入 HandlerR，统一校验并加强授权与事务一致性

## 变更目的

本 PR 在 [Clean Architecture 重构 #2](https://github.com/q6781087/SmartKB/pull/2) 的基础上，将工具、文档、知识库、权限、配置与模型管理拆成按用例组织的命令和查询。各用例集中处理输入校验和对象级授权，明确数据库提交、缓存失效和后台入队的先后顺序。

HTTP 层保留 Minimal API、现有路由、请求与响应 DTO、角色策略和写操作审计。应用层按用例决定授权和事务边界，读写继续共享 PostgreSQL 和请求作用域内的 `SmartKbDbContext`。本次无需数据库迁移、前端改造或新增部署服务。

## 迁移范围

| 阶段 | 模块及路由 | 命令 | 查询 | 接口 |
| --- | --- | --- | --- | ---: |
| 1 · `89873a2` | 工具管理 `/api/agent-tools` | 创建、更新、删除、启停、试运行、覆盖授权 | 列表、详情、授权 | 9 |
| 2 · `aefa528` | 文档管理 `/api/kbs/{kbId}/documents` | 上传、重试、删除、覆盖授权 | 列表、授权 | 6 |
| 3 · `d5e811d` | 知识库管理 `/api/kbs` | 创建、修改、删除 | 列表 | 4 |
| 3 · `d5e811d` | 权限管理 `/api/kbs/{kbId}/permissions`、`/api/kbs/permissions` | 授予、回收 | 库授权列表 | 3 |
| 4 · `d1c68ed` | 配置管理 `/api/settings` | 保存、恢复默认 | 配置、来源与重建任务快照 | 3 |
| 4 · `d1c68ed` | 模型管理 `/api/settings/models` | 测试连接、排队重建、放弃待应用配置 | — | 3 |
| **合计** | | **20** | **8** | **28** |

另有 1 个内部查询 `GetAccessibleKbIdsQuery`，由 `ChatHub` 和兼容网关的 `/v1/models`、`/v1/chat/completions` 复用，不增加 HTTP 接口。

其余 19 个 `/api` 端点继续直接调用应用服务，涵盖认证、用户、角色、会话、审计和 AI 用量。两个 `/v1` 端点保留协议适配职责。SignalR 流式事件、AI 编排、文档后台处理和向量重建继续使用原有执行方式。

## 设计与审查重点

### 请求分发和输入校验

- [统一注册入口](../src/SmartKB.Api/ApplicationCqrsRegistration.cs) 由 `Program.cs` 调用，一次扫描 Application 程序集。通过中央包管理固定 HandlerR 和 HandlerR.FluentValidation 为 `1.0.1`，FluentValidation 为 `12.2.0`。
- 端点通过 `ISender.SendAsync` 传递命令或查询及取消令牌。工具创建、修改、试运行和配置保存注册了请求校验器。依赖数据库状态的校验留在处理器内。
- [异常中间件](../src/SmartKB.Api/Problems/ExceptionProblemMiddleware.cs) 将请求校验异常映射为 HTTP 400 ProblemDetails，保留 `message`，并在 `errors` 中按字段返回详细信息。

### 对象级授权和事务

- **建库与授权**　[创建知识库](../src/SmartKB.Application/Features/KnowledgeBases/KnowledgeBaseCommands.cs) 与创建者的 Manage 授权一次保存。[授予权限](../src/SmartKB.Application/Features/Permissions/PermissionCommands.cs) 时先锁定目标库并验证 Manage，再查询授权主体和检查重复记录。撤权按授权记录的实际归属加锁，锁内再次核对归属。
- **可见范围**　[权限查询](../src/SmartKB.Application/Features/Permissions/PermissionQueries.cs) 使用已认证身份，合并用户直接授权和角色授权。管理员返回 `null`，无授权用户返回空列表。文档列表继续按文档级白名单过滤。
- **上传与删除**　[上传处理器](../src/SmartKB.Application/Features/Documents/UploadDocumentCommand.cs) 在复制文件之前和建档事务中分别验证管理权与库状态，失败时尝试清理文件。上传和重试在保存后入队。[删除处理器](../src/SmartKB.Application/Features/Documents/DocumentCommands.cs) 将分块、台账行、授权及文档记录放在同一事务内删除，提交后清理文件。文件系统和队列不参与数据库事务。
- **配置与缓存**　[保存与恢复默认](../src/SmartKB.Application/Features/Settings/SettingsCommands.cs) 共用独占模型锁和嵌入配置暂存规则。配置和重建任务一次提交，成功后才使缓存失效，缓存版本防止旧读回填。运行时仍由 `SettingsService` 提供生效配置。

### 兼容性与有意收紧的输入边界

- 工具参数 JSON 数组含非对象元素时，返回带位置的 400 错误。工具注册表跳过异常配置，其他工具仍可加载。拒绝非正数知识库 ID、去除首尾空格后与内置工具重名的名称。
- 配置更新拒绝大小写不同的重复键，空对象保留原有 400 提示。知识库名称按 PostgreSQL 的字符计数规则限制为 128 个字符。
- [模型探测](../src/SmartKB.AI/ModelConnectionTester.cs) 通过 `IModelConnectionTester` 执行，保持 20 秒超时与 1024 维校验，不保存测试配置。表单错误返回 400，远程模型调用失败仍以 200 返回测试结果。
- [重建命令](../src/SmartKB.Application/Features/Settings/EmbeddingRebuildCommands.cs) 仅接受 `pending` 或 `failed` 任务。成功排队返回 202，放弃待应用配置不会中断运行中的任务。重建成功前继续使用旧模型和向量。

## 验证记录

以下结果来自第四阶段提交 `d1c68ed` 的测试记录。全量测试已包含非宿主测试。

| 验证 | 结果 |
| --- | --- |
| `dotnet test SmartKB.slnx --no-restore --filter "Category!=Hosting"` | 488 项通过 |
| `dotnet test SmartKB.slnx --no-restore` | 498 项通过，0 失败，0 跳过 |

回归覆盖 HandlerR 实际分发、无效输入不写库、跨库越权、并发重复授权、真实 PostgreSQL 事务回滚、文档清理、缓存竞争、审计和 HTTP 响应格式。模型连接测试使用模拟上游，未覆盖各厂商真实账号与网络环境。

## 合并前检查

- [ ] 等待 [PR #2](https://github.com/q6781087/SmartKB/pull/2) 合并后，以 `q6781087/SmartKB:main` 为基线复核差异。若上游采用压缩合并，按上表顺序重放四阶段提交和后续文档提交，避免重复引入 #2 的改动。
- [ ] 在最终基线上还原依赖并重新执行全量测试及 `dotnet list SmartKB.slnx package --vulnerable --include-transitive --no-restore`。
- [ ] 下载或在本地打开[交互式架构图](design/architecture.html)，从「CQRS 业务接口」核对管理用例，从「问答链路」和「文档入库」核对权限传播及提交顺序。
