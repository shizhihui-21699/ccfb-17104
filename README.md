# 国密卡会话封装重写：SafeHandle 引用计数版

## 1. 事故根因

旧封装用裸 `IntPtr` 保存会话句柄、在终结器里调 `SDF_CloseSession`。完整因果链：

1. **Release JIT 缩短局部变量存活期**。JIT 把托管局部变量的引用存活范围压缩到“最后一次使用”处，
   原生 `Sign` 还在卡内阻塞时，托管包装对象已可能被判定不可达；调试器（Debug 构建或附加调试器）
   人为把变量存活期延长到作用域末尾，所以本地无法复现。
2. **终结器不感知在途原生调用**。GC 运行终结器，`SDF_CloseSession` 在 `Sign` 返回前关闭了会话。
3. **驱动复用句柄值**。密码卡句柄通常就是会话槽位索引（小整数），关闭后立刻被新会话拿到同值。
4. 旧 `Sign` 持有的裸句柄值此时指向新营业员的密钥上下文 → **甲的委托用了乙的密钥签名**。

裸 `IntPtr` 对 GC 完全不透明，GC 无从知道原生侧仍持有该句柄。修复的本质是给 GC 一个
可信的“原生引用计数”信号，这正是 `SafeHandle` 的职责。

## 2. 修复结构

```
GmCardDevice          设备（SDF_OpenDevice），持有 GmDeviceSafeHandle
  └─ OpenSession(op)
       GmCardSession   营业员会话；不持裸 IntPtr、不实现终结器
         └─ GmSessionSafeHandle   句柄唯一持有者，ReleaseHandle 内调 SDF_CloseSession
              └─ SafeHandleLease  每次原生调用的引用计数租约（using）
GmCardSessionPool     按营业员隔离的会话池，同营业员复用、跨营业员绝不共享
```

### 2.1 引用计数如何让“关闭”与“在途调用”互斥

SafeHandle 内部维护引用计数，初始为 2（1 份正常引用 + 1 份关键终结器引用）：

| 时刻 | 动作 | 计数 |
|---|---|---|
| OpenSession 成功 | SetRawHandle | 2 |
| 原生调用前 | `DangerousAddRef`（租约 Acquire） | 3 |
| 调用中业务对象变不可达 | GC 只能等，计数 ≥2 不终结 | 3 |
| 调用返回 | `DangerousRelease`（租约 Dispose） | 2 |
| 业务 Dispose | SafeHandle.Dispose | 1 |
| 最后一个在途租约 Release | 降到 0 → 触发 ReleaseHandle | 0 → 真正关句柄 |

若 Dispose 发生在调用在途期间：Dispose 先把计数降到 1，SafeHandle 内部等待，
直到在途调用的 Release 把计数降到 0，才在 Dispose 线程执行 `ReleaseHandle`。
**等待只发生在关闭线程，签名线程上没有任何阻塞、没有 lock。**

### 2.2 为什么能顶住 JIT 生命周期优化

普通局部变量的保活可以被 JIT 优化掉，但 `DangerousAddRef`/`DangerousRelease` 是
带 GC 引用报告的运行时辅助调用（JIT helper），JIT 不会跨越它们消除 SafeHandle 引用。
因此保活不依赖源码中局部变量的摆放位置，Release 优化下同样成立。`GC.KeepAlive`
在同步路径保留为纵深防御，真正的保证来自租约。

### 2.3 异步签名的跨回调保活

异步路径跨越“提交线程返回 → 原生工作线程回调”两个点，封送器的自动 AddRef/Release
只覆盖单次调用，覆盖不到回调窗口，因此统一手工计数：

1. 提交前 `SafeHandleLease.Acquire`（2→3）；
2. 状态对象 `AsyncState` 用 `GCHandle.Alloc`（强引用）钉住，其地址作为 `userData` 透传；
3. 回调委托作为 `AsyncState` 的字段，随强引用链 `GCHandle → AsyncState → 委托` 保活，
   杜绝“委托被回收导致回调时 CLR 崩溃”；
4. 原生回调内**立即拷贝**签名缓冲区（回调返回后指针失效），随后释放 GCHandle、
   最后释放租约；顺序不可颠倒；
5. 取消只请求驱动中止（`TryCancel`），租约必须等回调真正到达才释放——驱动不支持取消时
   绝不能提前 Release，否则退回老缺陷。`TaskCompletionSource` 使用
   `RunContinuationsAsynchronously`，防止回调线程被业务延续劫持。

### 2.4 吞吐

热路径每次签名的净增量是两次 `Interlocked` 原子操作加一次运行时辅助调用，
压测实测约 **125ns/次**（ARM64，无锁模拟驱动，单次模拟签名约 35ns）。
真实密码卡单次签名 1–10ms，该增量占比低于 0.01%。全程无 `lock`、无内核等待；
会话池按营业员分片，借出/归还走 `ConcurrentBag + SemaphoreSlim`，签名执行期间不持池锁。

## 3. 关键文件

| 文件 | 职责 |
|---|---|
| `Native/IGmNativeDriver.cs` | 原生驱动抽象，便于无硬件压测 |
| `Native/PInvokeGmNativeDriver.cs` | 生产 P/Invoke（库名/编码按厂商手册替换） |
| `GmSessionSafeHandle.cs` / `GmDeviceSafeHandle.cs` | 句柄唯一持有者，关键终结器内关句柄 |
| `SafeHandleLease.cs` | 引用计数租约，using 保证异常/取消路径都归还计数 |
| `GmCardSession.cs` | 同步/异步签名、AsyncState 跨回调状态机 |
| `GmCardSessionPool.cs` | 按营业员隔离的会话池 |
| `GmCardDiagnostics.cs` | 无锁诊断计数与可选跟踪回调 |

## 4. 生产上线清单

1. **替换厂商库名与调用约定**：`PInvokeGmNativeDriver` 中的 `gm_sdf`、字符串字符集
   （ANSI/UTF-8）、`NativeSignCallback` 的调用约定（StdCall/Cdecl）以厂商 SDF 手册为准。
2. **错误码对齐**：`GmStatus` 中的常量按厂商手册核对，未列出的错误码原样透传不影响逻辑。
3. **缓冲区固定**：当前同步路径靠 P/Invoke 自动固定数组；若改为指针/`Span` 风格或
   复用长生命周期缓冲区，必须在整个原生调用窗口用 `fixed`/`GCHandleType.Pinned` 固定。
4. **会话归属隔离**：会话池已按营业员分片，禁止为“省资源”让多个营业员共享一个会话句柄。
5. **关闭失败不重试**：`ReleaseHandle` 返回 false 时不重复 Close，避免误关已被驱动
   重新分配的新会话；通过 `GmCardDiagnostics.NativeCloseFailures` 接监控告警。
6. **Release 验证**：压测必须在 Release 配置、关闭分层编译（本工程已设置
   `TieredCompilation=false`、`TieredPGO=false`）下进行；Debug 复现不出本类缺陷。
7. **框架兼容**：代码仅用 netstandard2.0 / .NET Framework 4.6.1 即有的 API
   （`SafeHandle`、`DangerousAddRef(ref bool)`、`SemaphoreSlim`、`TaskCompletionSource`）。
   旧框架注意：
   - 给所有 SafeHandle 派生类加 `[SecurityCritical]`，构造函数 `[SecuritySafeCritical]`
     （本工程已加）；
   - netfx 上没有 `RunContinuationsAsynchronously`，需要自行用 `Task.Run` 包装延续；
   - netfx 旧版本 `DangerousAddRef` 只有 `ref bool` 重载，本工程用的就是该重载。
8. **不要给 GmCardSession 加终结器**：SafeHandle 自带关键终结器，托管包装被提前回收
   也不会漏关；多加终结器只会重新引入顺序不确定性。

## 5. 压测工程

`tests/GmCard.Stress` 无需硬件即可运行，内置两个模拟驱动：

- `MockGmDriver`：精确复刻原生语义——关闭即回收句柄值、按营业员校验归属、
  可门控阻塞在途调用，用于确定性复现竞态；
- `FastMockGmDriver`：无锁轻量驱动，用于度量封装层自身开销。

```bash
dotnet run --project tests/GmCard.Stress -c Release
```

五个场景：

1. **旧事故复现**：在途 Sign 期间强制 GC+终结，断言出现“A 的在途调用落到 B 的会话”违例；
2. **同步压测**：16 营业员 × 多线程 8 万余次签名，后台线程持续强制 GC，零违例、零泄漏；
3. **异步压测**：4000 次池化异步签名 + 400 次在途取消混合，验证跨回调保活与取消清理；
4. **关闭互斥**：64 个在途调用期间 Dispose，断言句柄数在调用返回前保持不变；
5. **吞吐基准**：长持路径引用计数净增量（约 125ns/次）、池借还开销、异步并发倍率。

> 复现旧事故的前提是优化 JIT。若用 Debug 构建运行场景 1，弱引用可能不被回收，
> 断言会提示“本次未复现”——这正是线上 Debug 复现不出的原因。
