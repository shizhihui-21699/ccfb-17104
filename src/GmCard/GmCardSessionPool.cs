using System.Collections.Concurrent;

namespace GmCard;

/// <summary>
/// 按营业员隔离的会话池。
///
/// 吞吐设计：
/// - 池化只在“同一营业员”维度内复用，绝不跨营业员共享句柄，密钥上下文物理隔离；
/// - 借出/归还走 ConcurrentBag + SemaphoreSlim，签名执行期间不持有任何池级锁；
/// - 高频时段的实际开销就是一次 Interlocked 出袋/入袋，瓶颈仍在密码卡硬件本身。
/// </summary>
public sealed class GmCardSessionPool : IDisposable
{
    private readonly GmCardDevice _device;
    private readonly int _maxSessionsPerOperator;
    private readonly ConcurrentDictionary<string, OperatorPool> _pools = new();
    private int _disposed;

    public GmCardSessionPool(GmCardDevice device, int maxSessionsPerOperator = 8)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        if (maxSessionsPerOperator <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSessionsPerOperator));
        }
        _maxSessionsPerOperator = maxSessionsPerOperator;
    }

    /// <summary>同步借出会话，池满时阻塞等待。</summary>
    public Rental Rent(string operatorId)
    {
        ThrowIfDisposed();
        var pool = _pools.GetOrAdd(operatorId, id => new OperatorPool(_device, id, _maxSessionsPerOperator));
        return pool.Rent();
    }

    /// <summary>异步借出会话，池满时异步等待，不占线程。</summary>
    public async Task<Rental> RentAsync(string operatorId)
    {
        ThrowIfDisposed();
        var pool = _pools.GetOrAdd(operatorId, id => new OperatorPool(_device, id, _maxSessionsPerOperator));
        return await pool.RentAsync().ConfigureAwait(false);
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(GmCardSessionPool));
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        foreach (var pool in _pools.Values)
        {
            pool.Dispose();
        }
        _pools.Clear();
    }

    /// <summary>借据：using 结束即自动归还。</summary>
    public readonly struct Rental : IDisposable
    {
        private readonly OperatorPool _pool;
        private readonly GmCardSession _session;

        internal Rental(OperatorPool pool, GmCardSession session)
        {
            _pool = pool;
            _session = session;
        }

        public GmCardSession Session => _session;

        public void Dispose() => _pool.Return(_session);
    }

    internal sealed class OperatorPool : IDisposable
    {
        private readonly GmCardDevice _device;
        private readonly string _operatorId;
        private readonly ConcurrentBag<GmCardSession> _idle = new();
        private readonly SemaphoreSlim _permits;
        private int _created;
        private int _disposed;

        internal OperatorPool(GmCardDevice device, string operatorId, int maxSessions)
        {
            _device = device;
            _operatorId = operatorId;
            _permits = new SemaphoreSlim(maxSessions, maxSessions);
        }

        internal Rental Rent()
        {
            _permits.Wait();
            try
            {
                return new Rental(this, TakeOrCreate());
            }
            catch
            {
                _permits.Release();
                throw;
            }
        }

        internal async Task<Rental> RentAsync()
        {
            await _permits.WaitAsync().ConfigureAwait(false);
            try
            {
                return new Rental(this, TakeOrCreate());
            }
            catch
            {
                _permits.Release();
                throw;
            }
        }

        private GmCardSession TakeOrCreate()
        {
            if (_idle.TryTake(out var session))
            {
                return session;
            }
            Interlocked.Increment(ref _created);
            return _device.OpenSession(_operatorId);
        }

        internal void Return(GmCardSession session)
        {
            _idle.Add(session);
            _permits.Release();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            while (_idle.TryTake(out var session))
            {
                session.Dispose();
            }
            _permits.Dispose();
        }
    }
}
