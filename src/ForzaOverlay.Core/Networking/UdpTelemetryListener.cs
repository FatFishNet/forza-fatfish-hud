using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ForzaOverlay.Core.Telemetry;

namespace ForzaOverlay.Core.Networking;

public sealed class UdpTelemetryListener : IDisposable, IAsyncDisposable
{
    public const int DefaultPort = 23333;
    private const int ErrorRetryDelayMs = 100;
    private const long SocketErrorLogIntervalMs = 5000;

    private readonly int _port;
    private readonly IPAddress _bindAddress;
    private readonly Channel<TelemetryFrame> _channel;

    private UdpClient? _client;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private long _packetsReceived;
    private long _packetsConsumed;
    private long _lastSocketErrorLogTickMs;
    private volatile LatestFrameSnapshot? _latestFrame;
    private readonly object _lifecycleGate = new();
    private bool _started;
    private bool _disposed;

    public UdpTelemetryListener(int port = DefaultPort, IPAddress? bindAddress = null)
    {
        _port = port;
        _bindAddress = bindAddress ?? IPAddress.Loopback;
        _channel = Channel.CreateBounded<TelemetryFrame>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
    }

    public int Port => _port;
    public IPAddress BindAddress => _bindAddress;
    public long PacketsReceived => Interlocked.Read(ref _packetsReceived);
    public long PacketsConsumed => Interlocked.Read(ref _packetsConsumed);
    public long PacketsDropped => Math.Max(0L, PacketsReceived - PacketsConsumed);

    public void Start()
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                throw new InvalidOperationException("Listener has already been started.");
            }

            var client = new UdpClient();
            try
            {
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                client.Client.Bind(new IPEndPoint(_bindAddress, _port));
                var cts = new CancellationTokenSource();

                _client = client;
                _cts = cts;
                _started = true;
                _receiveLoop = Task.Run(() => ReceiveLoopAsync(client, cts.Token));
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    public async IAsyncEnumerable<TelemetryFrame> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (TelemetryFrame frame in _channel.Reader.ReadAllAsync(cancellationToken)
                           .ConfigureAwait(false))
        {
            Interlocked.Increment(ref _packetsConsumed);
            yield return frame;
        }
    }

    /// <summary>读取最近一次有效遥测快照，不消费渲染通道。</summary>
    public bool TryPeekLatest(out TelemetryFrame frame)
    {
        LatestFrameSnapshot? latest = _latestFrame;
        if (latest is null)
        {
            frame = default;
            return false;
        }

        frame = latest.Value;
        return true;
    }

    /// <summary>消费渲染通道；仅渲染线程可作为唯一读者调用。</summary>
    public bool TryReadLatest(out TelemetryFrame frame)
    {
        if (_channel.Reader.TryRead(out frame))
        {
            Interlocked.Increment(ref _packetsConsumed);
            return true;
        }

        return false;
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        UdpClient? client;
        Task? receiveLoop;
        lock (_lifecycleGate)
        {
            cts = _cts;
            client = _client;
            receiveLoop = _receiveLoop;
        }

        if (cts is null)
        {
            return;
        }

        try
        {
            await cts.CancelAsync().ConfigureAwait(false);
            client?.Close();

            if (receiveLoop is not null)
            {
                await receiveLoop.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 取消是正常停止路径。
        }
        catch (ObjectDisposedException)
        {
            // 与 Dispose 并发时资源可能已经释放。
        }
    }

    private async Task ReceiveLoopAsync(UdpClient client, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await client.ReceiveAsync(cancellationToken).ConfigureAwait(false);

                if (TelemetryPacketParser.TryParse(result.Buffer, Environment.TickCount64, out TelemetryFrame frame))
                {
                    Interlocked.Increment(ref _packetsReceived);
                    ForzaOverlay.Core.Logging.PerfRecorder.OnPacket(frame.ReceivedTickMs);
                    _latestFrame = new LatestFrameSnapshot(frame);
                    _channel.Writer.TryWrite(frame);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                long now = Environment.TickCount64;
                long lastLog = Interlocked.Read(ref _lastSocketErrorLogTickMs);
                if (lastLog == 0L || now - lastLog >= SocketErrorLogIntervalMs)
                {
                    if (Interlocked.CompareExchange(ref _lastSocketErrorLogTickMs, now, lastLog) == lastLog)
                    {
                        ForzaOverlay.Core.Logging.Diagnostics.Write(
                            $"[UDP] SocketError {ex.SocketErrorCode}: {ex.Message}");
                    }
                }

                try
                {
                    await Task.Delay(ErrorRetryDelayMs, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                // UDP 接收/解析边界只兜底参数与无效状态错误；日志后保持原有退避重试。
                ForzaOverlay.Core.Logging.Diagnostics.Write($"[UDP] 接收异常: {ex.Message}");
                try
                {
                    await Task.Delay(ErrorRetryDelayMs, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    public void Dispose()
    {
        DisposeCore();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        DisposeCore();
        GC.SuppressFinalize(this);
    }

    private void DisposeCore()
    {
        CancellationTokenSource? cts;
        UdpClient? client;
        Task? receiveLoop;
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            cts = _cts;
            client = _client;
            receiveLoop = _receiveLoop;
        }

        _channel.Writer.TryComplete();
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放的取消源无需重复处理。
        }
        client?.Close();
        receiveLoop?.Wait(TimeSpan.FromMilliseconds(500));
        cts?.Dispose();
    }

    private sealed record LatestFrameSnapshot(TelemetryFrame Value);
}
