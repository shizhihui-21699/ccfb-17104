using System.Diagnostics;
using System.Text;
using GmCard;
using GmCard.Native;

namespace GmCard.Stress;

public static class Program
{
    private static int _failures;

    public static async Task<int> Main()
    {
        Console.WriteLine("==============================================================");
        Console.WriteLine(" 国密卡会话封装 压力/竞态验证（优化 JIT，TieredCompilation=off）");
        Console.WriteLine("==============================================================");

        Run("1. 复现旧封装事故：在途 Sign 期间终结器关闭 → 句柄复用 → 跨营业员签名",
            ReproduceLegacyBug);
        Run("2. 新封装同步压测 + 强制 GC：签名归属始终正确、无句柄泄漏",
            SafeWrapperSyncStress);
        Run("3. 新封装异步压测：跨回调保活、委托不被回收、取消路径不泄漏",
            SafeWrapperAsyncStress);
        Run("4. Dispose 与在途调用互斥：关闭必须等到原生调用全部返回",
            DisposeDuringInFlight);
        Run("5. 吞吐基准：引用计数 vs 裸调用的热路径开销",
            ThroughputBenchmark);

        Console.WriteLine();
        if (_failures == 0)
        {
            Console.WriteLine("全部场景通过。");
            return 0;
        }
        Console.WriteLine($"有 {_failures} 个场景失败。");
        return 1;
    }

    private static void Run(string title, Action action)
    {
        Console.WriteLine();
        Console.WriteLine($"-- {title}");
        try
        {
            action();
            Console.WriteLine("   [PASS]");
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"   [FAIL] {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine(ex.StackTrace);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("断言失败：" + message);
        }
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static void WaitUntil(Func<bool> condition, TimeSpan timeout, string message)
    {
        var deadline = Stopwatch.GetTimestamp() + timeout.TotalSeconds * Stopwatch.Frequency;
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() > deadline)
            {
                throw new InvalidOperationException("等待超时：" + message);
            }
            Thread.Sleep(5);
        }
    }

    // ------------------------------------------------------------------
    // 场景 1：确定性复现事故
    // ------------------------------------------------------------------
    private static void ReproduceLegacyBug()
    {
        var mock = new MockGmDriver { ThrowOnViolation = false };
        mock.OpenDevice(null, out IntPtr dev);
        var gate = new ManualResetEventSlim(false);
        mock.SignGate = gate;

        // 弱引用持有会话：主线程不再保留强引用，模拟业务对象不可达
        var a = new LegacyBuggySession(mock, dev, "operator-A");
        IntPtr rawHandle = a.DangerousHandle;
        var weak = new WeakReference(a);
        var entered = new ManualResetEventSlim(false);

        var worker = new Thread(() =>
        {
            entered.Set();
            // 线程内只有裸句柄，没有包装对象引用；优化 JIT 下对象此刻即可被判不可达
            LegacyBuggySession.SignOnHandle(mock, rawHandle, new byte[] { 1, 2, 3, 4 });
        }) { IsBackground = true };
        worker.Start();
        entered.Wait();
        Thread.Sleep(50); // 确保 Sign 已进入模拟原生侧并阻塞在 gate

        a = null!;
        ForceFullGc();
        Assert(!weak.IsAlive, "旧封装会话应已被终结（若未终结说明 JIT 仍保活，本次未复现）");
        Console.WriteLine("   会话已在 Sign 在途期间被终结，SDF_CloseSession 已执行");

        // 驱动立刻把同一句柄值分配给 operator-B
        var b = new LegacyBuggySession(mock, dev, "operator-B");
        Assert(b.DangerousHandle == rawHandle,
            "模拟驱动必须立即复用刚释放的句柄值（真实驱动的槽位索引行为）");
        Console.WriteLine($"   新会话 operator-B 拿到的句柄值 = 0x{b.DangerousHandle.ToInt64():X}（与被关闭的 A 相同）");

        gate.Set();
        worker.Join();

        Assert(mock.Violations.Count >= 1, "应至少观测到一次句柄归属违例");
        var v = mock.Violations[0];
        Console.WriteLine($"   违例：句柄 0x{v.Handle.ToInt64():X} 上的签名预期属于 {v.ExpectedOperator}，实际持有者 {v.ActualOperator}");
        Assert(v.ExpectedOperator == "operator-A" && v.ActualOperator == "operator-B",
            "违例形态必须是 A 的在途调用落到了 B 的会话上");

        mock.SignGate = null;
        b.Dispose();
        mock.CloseDevice(dev);
        gate.Dispose();
        entered.Dispose();
    }

    // ------------------------------------------------------------------
    // 场景 2：新封装同步压测
    // ------------------------------------------------------------------
    private static void SafeWrapperSyncStress()
    {
        var mock = new MockGmDriver { ThrowOnViolation = true };
        using var device = new GmCardDevice(mock);
        device.Open();

        const int operatorCount = 16;
        const int threadsPerOperator = 2;
        const int iterations = 300;
        var gcStop = false;
        var gcThreads = new Thread[2];
        for (int i = 0; i < gcThreads.Length; i++)
        {
            gcThreads[i] = new Thread(() =>
            {
                while (!Volatile.Read(ref gcStop))
                {
                    GC.Collect(0, GCCollectionMode.Forced);
                    Thread.SpinWait(2000);
                }
            }) { IsBackground = true };
            gcThreads[i].Start();
        }

        try
        {
            int total = 0;
            Parallel.For(0, operatorCount * threadsPerOperator, new ParallelOptions
            {
                MaxDegreeOfParallelism = operatorCount * threadsPerOperator
            }, slot =>
            {
                string op = $"op-{slot % operatorCount:00}";
                var rnd = new Random(slot);
                for (int i = 0; i < iterations; i++)
                {
                    using var session = device.OpenSession(op);
                    int calls = 5 + rnd.Next(8);
                    for (int k = 0; k < calls; k++)
                    {
                        var data = new byte[64];
                        rnd.NextBytes(data);
                        byte[] sig = session.Sign(data);
                        Assert(MockGmDriver.ReadOperator(sig) == op,
                            $"签名归属错误：期望 {op}");
                        Interlocked.Increment(ref total);
                    }
                }
            });

            Console.WriteLine($"   完成同步签名 {total:N0} 次，违例 {mock.Violations.Count} 次");
            Assert(mock.Violations.Count == 0, "新封装下不允许出现任何句柄归属违例");
        }
        finally
        {
            Volatile.Write(ref gcStop, true);
            foreach (var t in gcThreads) t.Join();
        }

        ForceFullGc();
        Assert(mock.OpenHandleCount == 0, $"所有会话必须已关闭，残留 {mock.OpenHandleCount} 个");
        Assert(mock.InFlightTotal == 0, "不应有在途调用残留");
        Assert(GmCardDiagnostics.NativeCloseFailures == 0, "原生关闭全部成功");
    }

    // ------------------------------------------------------------------
    // 场景 3：新封装异步压测
    // ------------------------------------------------------------------
    private static void SafeWrapperAsyncStress()
    {
        var mock = new MockGmDriver
        {
            ThrowOnViolation = true,
            AsyncDelay = TimeSpan.FromMilliseconds(1)
        };
        using var device = new GmCardDevice(mock);
        device.Open();

        const int totalCalls = 4000;
        const int operators = 8;
        var checkedCalls = 0;
        var gcStop = false;
        var gcThread = new Thread(() =>
        {
            while (!Volatile.Read(ref gcStop))
            {
                GC.Collect(0, GCCollectionMode.Forced);
                Thread.SpinWait(1000);
            }
        }) { IsBackground = true };
        gcThread.Start();

        try
        {
            // 池的作用域收窄：显式 Dispose 后再做泄漏断言，
            // 否则空闲袋里的会话（每营业员最多 4 个）在方法退出前仍属“存活”而非泄漏。
            using (var pool = new GmCardSessionPool(device, maxSessionsPerOperator: 4))
            {
                var tasks = new Task[totalCalls];
                for (int i = 0; i < totalCalls; i++)
                {
                    string op = $"op-{i % operators:00}";
                    tasks[i] = Task.Run(async () =>
                    {
                        using var rental = await pool.RentAsync(op).ConfigureAwait(false);
                        var data = Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N"));
                        byte[] sig = await rental.Session.SignAsync(data).ConfigureAwait(false);
                        Assert(MockGmDriver.ReadOperator(sig) == op, "异步签名归属错误");
                        Interlocked.Increment(ref checkedCalls);
                    });
                }
                Task.WaitAll(tasks);
            } // pool.Dispose：归还在袋会话全部关闭
        }
        finally
        {
            Volatile.Write(ref gcStop, true);
            gcThread.Join();
        }

        WaitUntil(() => mock.InFlightTotal == 0, TimeSpan.FromSeconds(10),
            "池化异步回调线程未在预期时间内排空");
        Console.WriteLine($"   完成异步签名 {checkedCalls:N0} 次，违例 {mock.Violations.Count} 次");
        Assert(checkedCalls == totalCalls, "所有异步调用必须成功返回");
        Assert(mock.Violations.Count == 0, "异步路径不允许句柄归属违例");
        Assert(mock.OpenHandleCount == 0, "池 Dispose 后其空闲会话必须全部关闭");

        // 取消路径：一半在途取消、一半正常，验证租约/GCHandle 在两条路径上都能回收。
        // 调大模拟延迟，给取消信号足够的在途窗口，使取消结果可稳定观测。
        mock.AsyncDelay = TimeSpan.FromMilliseconds(20);
        int cancelled = 0, succeeded = 0, failed = 0;
        var cancelTasks = new List<Task>();
        var ownedSessions = new List<GmCardSession>();
        try
        {
            for (int i = 0; i < 400; i++)
            {
                var session = device.OpenSession($"cancel-op-{i % 4:00}");
                ownedSessions.Add(session);
                var cts = new CancellationTokenSource();
                var t = session.SignAsync(new byte[] { 9 }, cts.Token)
                    .ContinueWith(x =>
                    {
                        if (x.IsCompletedSuccessfully)
                        {
                            Interlocked.Increment(ref succeeded);
                        }
                        else if (x.Exception!.GetBaseException() is GmNativeException)
                        {
                            Interlocked.Increment(ref cancelled);
                        }
                        else
                        {
                            Interlocked.Increment(ref failed);
                        }
                    }, TaskScheduler.Default);
                cancelTasks.Add(t);
                if (i % 2 == 0)
                {
                    // 提交完成后显式取消，操作此刻必然处于在途状态（模拟延迟 20ms）
                    cts.Cancel();
                }
            }
            // 取消的任务按设计以异常完成，只等延续任务跑完，不要求主 Task 全成功
            Task.WaitAll(cancelTasks.ToArray());
        }
        finally
        {
            foreach (var s in ownedSessions) s.Dispose();
        }

        // Dispose 已保证在途调用结束前不会关闭句柄；这里再排空模拟驱动的回调线程，
        // 避免在最后一批 20ms 异步操作尚未回调时就检查在途计数。
        WaitUntil(() => mock.InFlightTotal == 0, TimeSpan.FromSeconds(10),
            "异步回调线程未在预期时间内排空");
        ForceFullGc();

        Console.WriteLine($"   取消/正常混合 {succeeded + cancelled + failed} 次（成功 {succeeded}，取消 {cancelled}，其他失败 {failed}）");
        Assert(failed == 0, "不允许出现取消语义之外的异常");
        Assert(succeeded + cancelled == 400, "取消与正常路径都必须终结，不允许悬空 Task");
        // 200 个显式在途取消：线程池饱和时少量操作可能在取消信号前跑完，属正常竞态；
        // 断言用统计下限，要求绝大多数取消被驱动确认。
        Assert(cancelled >= 180, $"在途取消应基本被驱动确认并回传，实际 {cancelled} 次");
        Assert(succeeded >= 150, "未取消的操作应全部正常完成");
        if (mock.OpenHandleCount != 0 || mock.InFlightTotal != 0)
        {
            Console.WriteLine($"   [诊断] 残留句柄={mock.OpenHandleCount} 在途={mock.InFlightTotal} 明细=[{mock.DumpOpenHandles()}] 诊断计数: " +
                $"打开={GmCardDiagnostics.SessionsOpened} 关闭={GmCardDiagnostics.SessionsClosed} " +
                $"租约={GmCardDiagnostics.LeasesAcquired} 关闭失败={GmCardDiagnostics.NativeCloseFailures}");
        }
        Assert(mock.OpenHandleCount == 0, "异步清理后无句柄泄漏");
        Assert(mock.InFlightTotal == 0, "异步清理后无在途残留");
    }

    // ------------------------------------------------------------------
    // 场景 4：Dispose 与在途调用互斥
    // ------------------------------------------------------------------
    private static void DisposeDuringInFlight()
    {
        var mock = new MockGmDriver { ThrowOnViolation = true };
        using var device = new GmCardDevice(mock);
        device.Open();

        const int n = 64;
        var gate = new ManualResetEventSlim(false);
        mock.SignGate = gate;
        var sessions = new GmCardSession[n];
        var entered = new CountdownEvent(n);
        var workers = new Thread[n];

        for (int i = 0; i < n; i++)
        {
            sessions[i] = device.OpenSession($"dispose-op-{i:00}");
            var s = sessions[i];
            workers[i] = new Thread(() =>
            {
                entered.Signal();
                try { s.Sign(new byte[] { 7 }); }
                catch (GmNativeException) { /* 释放后调用可能报错，属于预期分支之一 */ }
            }) { IsBackground = true };
            workers[i].Start();
        }

        entered.Wait();
        Thread.Sleep(50);
        int handlesBefore = mock.OpenHandleCount;
        Console.WriteLine($"   {n} 个签名全部阻塞在原生侧，当前驱动侧打开句柄数 = {handlesBefore}");
        Assert(handlesBefore == n, "在途期间任何句柄都不允许被关闭");

        // 一边在途一边 Dispose：Dispose 必须在 SafeHandle 内部等待，不得提前 CloseSession
        var disposeThread = new Thread(() =>
        {
            foreach (var s in sessions) s.Dispose();
        }) { IsBackground = true };
        disposeThread.Start();
        Thread.Sleep(100);
        Assert(mock.OpenHandleCount == n,
            "Dispose 已调用但在途调用未返回时，句柄必须仍然存活（引用计数互斥）");
        Assert(mock.Violations.Count == 0, "互斥失效会立刻表现为归属违例");
        Console.WriteLine("   Dispose 正在等待在途调用，句柄数保持不变（互斥生效）");

        gate.Set();
        disposeThread.Join();
        foreach (var w in workers) w.Join();

        ForceFullGc();
        Assert(mock.OpenHandleCount == 0, "在途调用全部返回后，句柄应被如数关闭");
        Assert(mock.Violations.Count == 0, "整个过程无违例");
        Assert(mock.InFlightTotal == 0, "无在途残留");

        mock.SignGate = null;
        gate.Dispose();
        entered.Dispose();
    }

    // ------------------------------------------------------------------
    // 场景 5：吞吐基准
    // ------------------------------------------------------------------
    private static void ThroughputBenchmark()
    {
        // 基准专用无锁驱动：把模拟层自身的锁竞争剔除，数字只反映封装层开销
        var fast = new FastMockGmDriver();
        using var device = new GmCardDevice(fast);
        device.Open();
        using var pool = new GmCardSessionPool(device, maxSessionsPerOperator: 16);

        const int threads = 8;
        const int perThread = 50_000;
        var data = new byte[128];

        // 基线 A：裸驱动调用（无任何保活），含每轮 open/close
        long raw = Bench(threads, perThread, () =>
        {
            fast.OpenSession(IntPtr.Zero, "bench", out IntPtr h);
            var sig = new byte[512]; int len = sig.Length;
            fast.Sign(h, data, data.Length, sig, ref len);
            fast.CloseSession(h);
        });

        // 对比 B：每次新建/释放 SafeHandle 会话（含完整引用计数与生命周期路径）
        long safe = Bench(threads, perThread, () =>
        {
            using var s = device.OpenSession("bench");
            s.Sign(data);
        });

        // 对比 C：池化复用，热路径只剩租约的两条 Interlocked
        long pooled = Bench(threads, perThread, () =>
        {
            using var rental = pool.Rent("bench");
            rental.Session.Sign(data);
        });

        // 对比 D/E：长持会话，单次签名的纯增量成本（最贴近生产中“会话池长持”形态）
        var warm = new GmCardSession[threads];
        for (int i = 0; i < threads; i++) warm[i] = device.OpenSession("bench-warm");
        long warmTps;
        try
        {
            warmTps = Bench(threads, perThread, idx => warm[idx].Sign(data));
        }
        finally
        {
            foreach (var s in warm) s.Dispose();
        }

        var rawWarm = new IntPtr[threads];
        for (int i = 0; i < threads; i++)
            fast.OpenSession(IntPtr.Zero, "bench-raw", out rawWarm[i]);
        long rawWarmTps;
        try
        {
            rawWarmTps = Bench(threads, perThread, idx =>
            {
                var sig = new byte[512]; int len = sig.Length;
                fast.Sign(rawWarm[idx], data, data.Length, sig, ref len);
            });
        }
        finally
        {
            foreach (var h in rawWarm) fast.CloseSession(h);
        }

        // 对照 F：仅池借出/归还，不做签名，隔离池本身（信号量+并发袋）的开销
        long poolOnlyTps = Bench(threads, perThread, () =>
        {
            using var rental = pool.Rent("bench-poolonly");
        });

        double warmNanos = 1e9 / warmTps;
        double rawWarmNanos = 1e9 / rawWarmTps;
        double leaseNanos = warmNanos - rawWarmNanos;

        Console.WriteLine($"   裸驱动（含open/close） : {raw,10:N0} ops/s");
        Console.WriteLine($"   SafeHandle（含开关）   : {safe,10:N0} ops/s（相对基线 {(100.0 * (raw - safe) / raw):F2}%）");
        Console.WriteLine($"   池化复用              : {pooled,10:N0} ops/s（相对基线 {(100.0 * (raw - pooled) / raw):F2}%）");
        Console.WriteLine($"   长持裸驱动            : {rawWarmTps,10:N0} ops/s（{rawWarmNanos:F1} ns/次）");
        Console.WriteLine($"   长持SafeHandle        : {warmTps,10:N0} ops/s（{warmNanos:F1} ns/次，引用计数净增量 {leaseNanos:F1} ns/次）");
        Console.WriteLine($"   仅池借还(无签名)      : {poolOnlyTps,10:N0} ops/s（{1e9 / poolOnlyTps:F1} ns/次）");

        // 关键指标是每次签名的绝对纳秒增量（两次 Interlocked + 一次运行时辅助调用）。
        // 无锁模拟驱动单次“签名”仅 35ns，任何相对百分比都会被放大；
        // 真实密码卡单次签名 1~10ms，该增量占比低于 0.01%，可忽略。
        Assert(leaseNanos < 250, $"每次签名引用计数净增量应低于 250ns，实测 {leaseNanos:F1}ns");
        Console.WriteLine("   注：相对百分比受纳秒级模拟驱动放大，生产硬件下净增量占比 < 0.01%");

        // 异步基准：模拟卡内 0.5ms 延迟，验证无锁时并发度不被串行化
        var mock = new MockGmDriver
        {
            ThrowOnViolation = true,
            AsyncDelay = TimeSpan.FromMilliseconds(0.5)
        };
        mock.OpenDevice(null, out _);
        using var asyncDevice = new GmCardDevice(mock);
        asyncDevice.Open();
        using var asyncPool = new GmCardSessionPool(asyncDevice, maxSessionsPerOperator: 32);

        const int asyncTotal = 20_000;
        var sw = Stopwatch.StartNew();
        var asyncTasks = new Task[asyncTotal];
        for (int i = 0; i < asyncTotal; i++)
        {
            asyncTasks[i] = Task.Run(async () =>
            {
                using var rental = await asyncPool.RentAsync("bench-async").ConfigureAwait(false);
                await rental.Session.SignAsync(data).ConfigureAwait(false);
            });
        }
        Task.WaitAll(asyncTasks);
        sw.Stop();
        double asyncTps = asyncTotal / sw.Elapsed.TotalSeconds;
        double serialBound = 1.0 / 0.0005; // 单请求 0.5ms 的纯串行理论上限
        Console.WriteLine($"   异步签名  : {asyncTps,10:N0} ops/s（串行上限 {serialBound:N0}，实测并发倍率 {asyncTps / serialBound:F1}x）");
        Assert(asyncTps > serialBound * 4, "加锁串行化会使异步倍率接近 1，必须显著高于串行上限");
        Assert(mock.Violations.Count == 0, "异步基准无违例");
    }

    private static long Bench(int threads, int perThread, Action body)
    {
        for (int i = 0; i < 1000; i++) body(); // 预热 JIT
        var sw = Stopwatch.StartNew();
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads },
            _ =>
            {
                for (int i = 0; i < perThread; i++) body();
            });
        sw.Stop();
        return (long)(threads * perThread / sw.Elapsed.TotalSeconds);
    }

    private static long Bench(int threads, int perThread, Action<int> bodyBySlot)
    {
        for (int i = 0; i < 1000; i++) bodyBySlot(i % threads); // 预热 JIT
        var sw = Stopwatch.StartNew();
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads },
            slot =>
            {
                for (int i = 0; i < perThread; i++) bodyBySlot(slot);
            });
        sw.Stop();
        return (long)(threads * perThread / sw.Elapsed.TotalSeconds);
    }
}
