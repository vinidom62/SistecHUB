using System.Collections.Concurrent;

namespace SistecHub.Modulos.AcessoRemoto;

/// <summary>
/// Controla o fluxo de transferências de arquivos (upload, download, drag-and-drop e clipboard)
/// com janela deslizante por ACK e freio automático baseado em latência (RTT vs. baseline)
/// e atividade de entrada do usuário, evitando bufferbloat, picos de ping e travamentos de tela.
/// </summary>
internal sealed class AcessoRemotoTransferFlowController
{
    public const int MinWindowChunks = 1;
    public const int InitialWindowChunks = 4;
    public const int SlowStartThresholdChunks = 16;
    public const int MaxWindowChunks = 24;
    public const int InputActiveHealthyWindowCapChunks = 4;
    public const int FallbackMaxWindowChunks = 1;
    public const int UserInputActiveWindowMs = 400;
    public const int BaselineBucketCount = 4;
    public const int BaselineBucketDurationMs = 15_000;
    public const int DefaultAckWaitTimeoutMs = 2500;
    public const int DefaultMaxConsecutiveAckTimeouts = 6;
    public const int FastLatencyPollIntervalMs = 250;
    public const int IdleLatencyPollIntervalMs = 2000;

    private sealed class TransferWindow
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim WakeSignal = new(0, 1);
        public bool FlowControlEnabled;
        public long AckedOffset;
        public long LastSentOffset;
        public long LastChunkSentTickMs;
        public int ConsecutiveAckTimeouts;
        public bool IsClosed;

        public void Signal()
        {
            try
            {
                if (WakeSignal.CurrentCount == 0)
                    WakeSignal.Release();
            }
            catch
            {
                // Ignora SemaphoreFullException em corrida benigna
            }
        }
    }

    private sealed class TransferScope : IDisposable
    {
        private readonly AcessoRemotoTransferFlowController _owner;
        private readonly string? _transferId;
        private readonly TransferWindow? _window;
        private int _disposed;

        public TransferScope(AcessoRemotoTransferFlowController owner, string? transferId, TransferWindow? window)
        {
            _owner = owner;
            _transferId = transferId;
            _window = window;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.EndTransferInternal(_transferId, _window);
            }
        }
    }

    private readonly Func<long> _clockMs;
    private readonly object _metricsLock = new();
    private readonly ConcurrentDictionary<string, TransferWindow> _transfers = new(StringComparer.Ordinal);
    private readonly long[] _bucketStartMs = new long[BaselineBucketCount];
    private readonly int[] _bucketMinRttMs = new int[BaselineBucketCount];

    private bool _hasRttSample;
    private bool _hasExplicitRttSample;
    private int _latestRttMs;
    private double _smoothedRttMs;
    private int _baselineRttMs;
    private int _currentWindowChunks = InitialWindowChunks;
    private long _lastWindowIncreaseTickMs;

    private long _pendingPingSentTickMs;
    private long _lastUserInputTickMs;
    private int _activeTransferCount;

    public event Action<int>? ActiveTransferCountChanged;

    public int AckWaitTimeoutMs { get; set; } = DefaultAckWaitTimeoutMs;

    public int MaxConsecutiveAckTimeouts { get; set; } = DefaultMaxConsecutiveAckTimeouts;

    public AcessoRemotoTransferFlowController(Func<long>? clockMsProvider = null)
    {
        _clockMs = clockMsProvider ?? (() => Environment.TickCount64);
    }

    public int ActiveTransferCount => Math.Max(0, Volatile.Read(ref _activeTransferCount));

    public bool HasActiveTransfer => ActiveTransferCount > 0;

    public int RecommendedLatencyPollIntervalMs => HasActiveTransfer ? FastLatencyPollIntervalMs : IdleLatencyPollIntervalMs;

    public int BaselineRttMs
    {
        get
        {
            lock (_metricsLock)
            {
                return _hasRttSample ? _baselineRttMs : 0;
            }
        }
    }

    public int LatestRttMs
    {
        get
        {
            lock (_metricsLock)
            {
                return _hasRttSample ? _latestRttMs : 0;
            }
        }
    }

    public int CurrentWindowChunks
    {
        get
        {
            lock (_metricsLock)
            {
                return _currentWindowChunks;
            }
        }
    }

    public bool IsUserInputActive
    {
        get
        {
            long lastInput = Interlocked.Read(ref _lastUserInputTickMs);
            if (lastInput <= 0)
                return false;
            long elapsed = _clockMs() - lastInput;
            return elapsed >= 0 && elapsed <= UserInputActiveWindowMs;
        }
    }

    public void NotifyUserInputActivity()
    {
        Interlocked.Exchange(ref _lastUserInputTickMs, _clockMs());
    }

    public void RecordPingSent()
    {
        // Preserva o timestamp da primeira sonda ainda sem resposta para detectar travamento de fila.
        Interlocked.CompareExchange(ref _pendingPingSentTickMs, _clockMs(), 0);
    }

    public void RecordRttSample(int rttMs)
    {
        if (rttMs <= 0)
            return;

        long now = _clockMs();
        Interlocked.Exchange(ref _pendingPingSentTickMs, 0);

        lock (_metricsLock)
        {
            _hasExplicitRttSample = true;
            RecordRttSampleLocked(rttMs, explicitBaselineRttMs: 0, now);
        }
    }

    public void RecordRemoteTelemetry(int remoteRttMs, int remoteBaselineRttMs, bool remoteUserInputActive)
    {
        if (remoteUserInputActive)
        {
            NotifyUserInputActivity();
        }

        if (remoteRttMs <= 0)
            return;

        long now = _clockMs();
        lock (_metricsLock)
        {
            _hasExplicitRttSample = true;
            RecordRttSampleLocked(remoteRttMs, remoteBaselineRttMs, now);
        }
    }

    public (int CurrentRttMs, int BaselineRttMs, bool UserInputActive) GetTelemetrySnapshot()
    {
        long now = _clockMs();
        int rtt;
        int baseline;
        lock (_metricsLock)
        {
            baseline = _hasRttSample ? _baselineRttMs : 0;
            int effectiveDelta = GetEffectiveRttDeltaMsLocked(now);
            rtt = _hasRttSample
                ? Math.Max(_latestRttMs, baseline + effectiveDelta)
                : effectiveDelta;
        }

        return (rtt, baseline, IsUserInputActive);
    }

    public int GetEffectiveRttDeltaMs()
    {
        long now = _clockMs();
        lock (_metricsLock)
        {
            return GetEffectiveRttDeltaMsLocked(now);
        }
    }

    public int GetEffectiveWindowChunks(bool usedFileChannel)
    {
        if (!usedFileChannel)
            return FallbackMaxWindowChunks;

        long now = _clockMs();
        bool inputActive = IsUserInputActive;
        int window;
        int delta;
        lock (_metricsLock)
        {
            delta = GetEffectiveRttDeltaMsLocked(now);
            window = _currentWindowChunks;
        }

        if (delta > 120)
            window = MinWindowChunks;
        else if (delta > 60)
            window = Math.Min(window, 2);
        else if (delta > 25)
            window = Math.Min(window, 3);

        if (inputActive)
            window = Math.Min(window, delta > 25 ? MinWindowChunks : InputActiveHealthyWindowCapChunks);

        return Math.Clamp(window, MinWindowChunks, MaxWindowChunks);
    }

    public int ComputeNextChunkDelayMs(bool usedFileChannel, double localSendMs)
    {
        long now = _clockMs();
        bool inputActive = IsUserInputActive;
        int delta;
        lock (_metricsLock)
        {
            delta = GetEffectiveRttDeltaMsLocked(now);
        }

        if (!usedFileChannel)
        {
            // Fallback no canal principal: rate-limiting conservador para nunca bloquear ping/input/vídeo.
            int fallbackDelay = Math.Clamp(Math.Max(30, (int)Math.Round(localSendMs * 1.5)), 30, 140);
            if (delta > 120)
                fallbackDelay = Math.Max(fallbackDelay, Math.Clamp(100 + delta / 2, 100, 250));
            else if (delta > 60)
                fallbackDelay = Math.Max(fallbackDelay, 90);
            else if (delta > 25)
                fallbackDelay = Math.Max(fallbackDelay, 55);

            if (inputActive)
                fallbackDelay = Math.Max(fallbackDelay, 65);

            return Math.Clamp(fallbackDelay, 30, 250);
        }

        int delay;
        if (delta > 120)
        {
            // Freio forte: ping disparou muito acima do baseline (bufferbloat severo).
            delay = Math.Clamp(80 + (delta - 120) / 2, 80, 220);
        }
        else if (delta > 60)
        {
            // Freio moderado: fila do roteador começando a encher.
            delay = Math.Clamp(30 + (delta - 60) / 2, 30, 70);
        }
        else if (delta > 25)
        {
            // Freio leve: suaviza envio antes do ping subir demais.
            delay = Math.Clamp(10 + (delta - 25) / 2, 10, 28);
        }
        else
        {
            // Link saudável no canal dedicado: velocidade máxima controlada pela janela deslizante.
            // Só reduz levemente se o socket TCP local demorar muito para aceitar um chunk de 256 KB.
            delay = localSendMs > 45 ? Math.Clamp((int)Math.Round(localSendMs / 3.0), 4, 20) : 0;
        }

        if (inputActive && delta > 25)
        {
            // No canal dedicado, só aplica pausa adicional durante movimento de mouse/teclado se o link
            // já estiver demonstrando elevação real de latência; com link limpo, a redução temporária
            // da janela (InputActiveHealthyWindowCapChunks) evita freio artificial de ~31 ms no Windows.
            delay = Math.Max(delay, 35);
        }

        return Math.Clamp(delay, 0, 250);
    }

    public IDisposable BeginTransfer(string transferId, bool flowControlEnabled)
    {
        if (string.IsNullOrWhiteSpace(transferId))
            throw new ArgumentException("transferId must not be empty.", nameof(transferId));

        var window = new TransferWindow
        {
            FlowControlEnabled = flowControlEnabled,
            AckedOffset = 0,
            LastSentOffset = 0,
            LastChunkSentTickMs = 0,
            IsClosed = false
        };

        if (_transfers.TryRemove(transferId, out var previous))
        {
            lock (previous.Sync)
            {
                previous.IsClosed = true;
            }
            previous.Signal();
        }

        _transfers[transferId] = window;
        int count = Interlocked.Increment(ref _activeTransferCount);
        NotifyTransferCountChanged(count);
        return new TransferScope(this, transferId, window);
    }

    public IDisposable BeginPassiveTransfer()
    {
        int count = Interlocked.Increment(ref _activeTransferCount);
        NotifyTransferCountChanged(count);
        return new TransferScope(this, null, null);
    }

    public void OnChunkSent(string transferId, long chunkEndOffset)
    {
        if (string.IsNullOrEmpty(transferId))
            return;

        if (_transfers.TryGetValue(transferId, out var window))
        {
            long now = _clockMs();
            lock (window.Sync)
            {
                if (chunkEndOffset > window.LastSentOffset)
                    window.LastSentOffset = chunkEndOffset;
                if (window.LastChunkSentTickMs == 0)
                    window.LastChunkSentTickMs = now;
            }
        }
    }

    public void OnAckReceived(
        string transferId,
        long ackedOffset,
        int remoteRttMs = 0,
        int remoteBaselineRttMs = 0,
        bool remoteUserInputActive = false)
    {
        if (remoteUserInputActive)
        {
            NotifyUserInputActivity();
        }

        long measuredTurnaroundMs = 0;
        if (!string.IsNullOrEmpty(transferId) && _transfers.TryGetValue(transferId, out var window))
        {
            long now = _clockMs();
            bool advanced = false;
            lock (window.Sync)
            {
                if (ackedOffset > window.AckedOffset)
                {
                    window.AckedOffset = ackedOffset;
                    window.ConsecutiveAckTimeouts = 0;
                    advanced = true;
                }

                if (window.LastChunkSentTickMs > 0)
                {
                    long diff = now - window.LastChunkSentTickMs;
                    if (diff > 0 && diff <= 30_000)
                        measuredTurnaroundMs = diff;
                    window.LastChunkSentTickMs = ackedOffset < window.LastSentOffset ? now : 0;
                }
            }

            if (advanced)
            {
                window.Signal();
            }
        }

        if (remoteRttMs > 0)
        {
            RecordRemoteTelemetry(remoteRttMs, remoteBaselineRttMs, remoteUserInputActive: false);
        }
        else if (measuredTurnaroundMs > 0)
        {
            long now = _clockMs();
            lock (_metricsLock)
            {
                if (!_hasExplicitRttSample)
                {
                    RecordRttSampleLocked((int)measuredTurnaroundMs, explicitBaselineRttMs: 0, now);
                }
            }
        }
    }

    public async Task<bool> WaitForWindowSlotAsync(
        string transferId,
        long nextChunkOffset,
        bool usedFileChannel,
        CancellationToken ct,
        int chunkSize = AcessoRemotoProtocol.DefaultFileChunkSize)
    {
        if (string.IsNullOrEmpty(transferId))
            return true;

        if (!_transfers.TryGetValue(transferId, out var window))
            return false;

        int safeChunkSize = Math.Max(1, chunkSize);
        long waitStartedMs = _clockMs();

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            int allowedChunks = GetEffectiveWindowChunks(usedFileChannel);
            long allowedBytes = (long)allowedChunks * safeChunkSize;

            lock (window.Sync)
            {
                if (!window.FlowControlEnabled || window.IsClosed)
                    return !window.IsClosed;

                long inFlightBytes = nextChunkOffset - window.AckedOffset;
                if (inFlightBytes < allowedBytes)
                    return true;
            }

            long elapsedMs = _clockMs() - waitStartedMs;
            int timeoutMs = Math.Max(100, AckWaitTimeoutMs);
            if (elapsedMs >= timeoutMs)
            {
                // Timeout de segurança para evitar deadlock se um único ACK se perder:
                // reduz a janela para 1 chunk e libera o envio de uma sonda; após vários timeouts
                // consecutivos sem nenhum avanço de ACK, encerra a janela para interromper envio órfão.
                lock (_metricsLock)
                {
                    _currentWindowChunks = MinWindowChunks;
                }

                bool shouldClose = false;
                lock (window.Sync)
                {
                    window.ConsecutiveAckTimeouts++;
                    if (window.ConsecutiveAckTimeouts >= Math.Max(1, MaxConsecutiveAckTimeouts))
                    {
                        window.IsClosed = true;
                        shouldClose = true;
                    }
                }

                if (shouldClose)
                {
                    _transfers.TryRemove(new KeyValuePair<string, TransferWindow>(transferId, window));
                }
                return false;
            }

            int stepMs = (int)Math.Min(150, Math.Max(10, timeoutMs - elapsedMs));
            await window.WakeSignal.WaitAsync(stepMs, ct).ConfigureAwait(false);
        }
    }

    public bool IsTransferClosedOrTimedOut(string? transferId)
    {
        if (string.IsNullOrEmpty(transferId))
            return false;

        if (!_transfers.TryGetValue(transferId, out var window))
            return true;

        lock (window.Sync)
        {
            return window.IsClosed;
        }
    }

    public void CancelTransfer(string? transferId)
    {
        if (string.IsNullOrEmpty(transferId))
            return;

        if (_transfers.TryRemove(transferId, out var window))
        {
            lock (window.Sync)
            {
                window.IsClosed = true;
            }
            window.Signal();
        }
    }

    public void Reset()
    {
        foreach (var kv in _transfers)
        {
            if (_transfers.TryRemove(kv.Key, out var window))
            {
                lock (window.Sync)
                {
                    window.IsClosed = true;
                }
                window.Signal();
            }
        }

        Interlocked.Exchange(ref _pendingPingSentTickMs, 0);
        Interlocked.Exchange(ref _lastUserInputTickMs, 0);
        int prevActive = Interlocked.Exchange(ref _activeTransferCount, 0);

        lock (_metricsLock)
        {
            _hasRttSample = false;
            _hasExplicitRttSample = false;
            _latestRttMs = 0;
            _smoothedRttMs = 0;
            _baselineRttMs = 0;
            _currentWindowChunks = InitialWindowChunks;
            _lastWindowIncreaseTickMs = 0;
            Array.Clear(_bucketStartMs, 0, _bucketStartMs.Length);
            Array.Clear(_bucketMinRttMs, 0, _bucketMinRttMs.Length);
        }

        if (prevActive > 0)
        {
            NotifyTransferCountChanged(0);
        }
    }

    private void EndTransferInternal(string? transferId, TransferWindow? expectedWindow)
    {
        if (!string.IsNullOrEmpty(transferId) && expectedWindow is not null)
        {
            if (_transfers.TryRemove(new KeyValuePair<string, TransferWindow>(transferId, expectedWindow)))
            {
                lock (expectedWindow.Sync)
                {
                    expectedWindow.IsClosed = true;
                }
                expectedWindow.Signal();
            }
        }
        else if (!string.IsNullOrEmpty(transferId) && _transfers.TryRemove(transferId, out var window))
        {
            lock (window.Sync)
            {
                window.IsClosed = true;
            }
            window.Signal();
        }

        int remaining = Interlocked.Decrement(ref _activeTransferCount);
        if (remaining < 0)
        {
            Interlocked.Exchange(ref _activeTransferCount, 0);
            remaining = 0;
        }

        if (remaining == 0)
        {
            // Ancora o baseline pré-transferência no bucket atual ao encerrar, evitando que uma
            // transferência longa (>60s) expire o baseline antigo na primeira amostra pós-transferência.
            long now = _clockMs();
            lock (_metricsLock)
            {
                if (_hasRttSample && _baselineRttMs > 0)
                {
                    int bucketIdx = (int)((Math.Max(0L, now) / BaselineBucketDurationMs) % BaselineBucketCount);
                    long bucketStart = (Math.Max(0L, now) / BaselineBucketDurationMs) * BaselineBucketDurationMs;
                    _bucketStartMs[bucketIdx] = bucketStart;
                    _bucketMinRttMs[bucketIdx] = _baselineRttMs;
                }
            }
        }

        NotifyTransferCountChanged(remaining);
    }

    private void NotifyTransferCountChanged(int count)
    {
        try
        {
            ActiveTransferCountChanged?.Invoke(count);
        }
        catch
        {
        }
    }

    private void RecordRttSampleLocked(int rttMs, int explicitBaselineRttMs, long now)
    {
        int clampedRtt = Math.Max(1, rttMs);

        if (!_hasRttSample)
        {
            _hasRttSample = true;
            _latestRttMs = clampedRtt;
            _smoothedRttMs = clampedRtt;
            int initialBaseline = explicitBaselineRttMs > 0
                ? Math.Min(clampedRtt, explicitBaselineRttMs)
                : clampedRtt;
            _baselineRttMs = Math.Max(1, initialBaseline);
            int bucketIdx = (int)((Math.Max(0L, now) / BaselineBucketDurationMs) % BaselineBucketCount);
            long bucketStart = (Math.Max(0L, now) / BaselineBucketDurationMs) * BaselineBucketDurationMs;
            _bucketStartMs[bucketIdx] = bucketStart;
            _bucketMinRttMs[bucketIdx] = _baselineRttMs;
            _lastWindowIncreaseTickMs = now;
        }
        else
        {
            _latestRttMs = clampedRtt;
            _smoothedRttMs = (_smoothedRttMs * 0.65) + (clampedRtt * 0.35);

            if (explicitBaselineRttMs > 0)
            {
                _baselineRttMs = Math.Max(1, Math.Min(clampedRtt, explicitBaselineRttMs));
            }
            else
            {
                UpdateBaselineBucketsLocked(clampedRtt, now);
            }
        }

        int delta = GetEffectiveRttDeltaMsLocked(now);
        if (delta <= 25)
        {
            if (now - _lastWindowIncreaseTickMs >= 250 && _currentWindowChunks < MaxWindowChunks)
            {
                // Aceleração exponencial (slow-start) até SlowStartThresholdChunks e crescimento aditivo depois.
                int nextWindow = _currentWindowChunks < SlowStartThresholdChunks
                    ? Math.Min(SlowStartThresholdChunks, _currentWindowChunks * 2)
                    : Math.Min(MaxWindowChunks, _currentWindowChunks + 4);
                _currentWindowChunks = Math.Max(_currentWindowChunks + 1, Math.Min(MaxWindowChunks, nextWindow));
                _lastWindowIncreaseTickMs = now;
            }
        }
        else if (delta <= 60)
        {
            _currentWindowChunks = Math.Min(_currentWindowChunks, 3);
            _lastWindowIncreaseTickMs = now;
        }
        else if (delta <= 120)
        {
            _currentWindowChunks = Math.Min(_currentWindowChunks, 2);
            _lastWindowIncreaseTickMs = now;
        }
        else
        {
            _currentWindowChunks = MinWindowChunks;
            _lastWindowIncreaseTickMs = now;
        }
    }

    private void UpdateBaselineBucketsLocked(int sampleRttMs, long now)
    {
        int bucketIdx = (int)((Math.Max(0L, now) / BaselineBucketDurationMs) % BaselineBucketCount);
        long bucketStart = (Math.Max(0L, now) / BaselineBucketDurationMs) * BaselineBucketDurationMs;

        // Qualquer RTT menor atualiza o baseline imediatamente (mesmo durante transferência).
        if (sampleRttMs < _baselineRttMs || _baselineRttMs <= 0)
        {
            _baselineRttMs = sampleRttMs;
            _bucketStartMs[bucketIdx] = bucketStart;
            _bucketMinRttMs[bucketIdx] = sampleRttMs;
            return;
        }

        // Enquanto uma transferência está ativa, não registra amostras infladas nos buckets
        // nem deixa o baseline subir (evita mascarar bufferbloat).
        if (Volatile.Read(ref _activeTransferCount) > 0)
            return;

        if (_bucketStartMs[bucketIdx] != bucketStart || _bucketMinRttMs[bucketIdx] <= 0 || sampleRttMs < _bucketMinRttMs[bucketIdx])
        {
            _bucketStartMs[bucketIdx] = bucketStart;
            _bucketMinRttMs[bucketIdx] = sampleRttMs;
        }

        // Em repouso, expira buckets antigos (> 60s) para acompanhar mudanças reais de rede.
        long minValidStart = now - ((long)BaselineBucketCount * BaselineBucketDurationMs);
        int rollingMin = int.MaxValue;
        for (int i = 0; i < BaselineBucketCount; i++)
        {
            if (_bucketMinRttMs[i] > 0 && _bucketStartMs[i] >= minValidStart)
            {
                if (_bucketMinRttMs[i] < rollingMin)
                    rollingMin = _bucketMinRttMs[i];
            }
        }

        if (rollingMin != int.MaxValue)
        {
            _baselineRttMs = rollingMin;
        }
    }

    private int GetEffectiveRttDeltaMsLocked(long now)
    {
        int baseRtt = _hasRttSample ? Math.Max(1, _baselineRttMs) : 0;
        int sampleDelta = _hasRttSample
            ? Math.Max(0, (int)Math.Round(Math.Max(_latestRttMs, _smoothedRttMs)) - baseRtt)
            : 0;

        long pendingStart = Interlocked.Read(ref _pendingPingSentTickMs);
        if (pendingStart > 0)
        {
            long elapsed = now - pendingStart;
            int overdueThreshold = Math.Max(baseRtt + 50, 120);
            if (elapsed > overdueThreshold)
            {
                int pendingDelta = (int)Math.Min(int.MaxValue, elapsed - Math.Max(baseRtt, 20));
                if (pendingDelta > sampleDelta)
                    return pendingDelta;
            }
        }

        return sampleDelta;
    }
}
