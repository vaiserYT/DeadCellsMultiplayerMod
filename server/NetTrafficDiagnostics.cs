using System.Diagnostics;
using System.Threading;
using Serilog;

namespace DeadCellsMultiplayerMod.Network;

/// <summary>Allocation-free aggregate transport diagnostics. Individual packets are never logged.</summary>
internal sealed class NetTrafficDiagnostics
{
    private long _sentLines;
    private long _sentBytes;
    private long _receivedLines;
    private long _receivedBytes;
    private long _sendErrors;
    private long _budgetDrops;
    private long _lastFlushTicks;

    public void RecordSent(int bytes)
    {
        Interlocked.Increment(ref _sentLines);
        Interlocked.Add(ref _sentBytes, Math.Max(0, bytes));
    }

    public void RecordTcpRead(ReadOnlySpan<byte> data)
    {
        Interlocked.Add(ref _receivedBytes, data.Length);
        Interlocked.Add(ref _receivedLines, data.Count((byte)'\n'));
    }

    public void RecordReceived(int bytes)
    {
        Interlocked.Increment(ref _receivedLines);
        Interlocked.Add(ref _receivedBytes, Math.Max(0, bytes));
    }

    public void RecordSendError()
    {
        Interlocked.Increment(ref _sendErrors);
    }

    public void RecordBudgetDrop()
    {
        Interlocked.Increment(ref _budgetDrops);
    }

    public void TryFlush(ILogger log, string role)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref _lastFlushTicks);
        if (previous != 0 && now - previous < Stopwatch.Frequency * 5L)
            return;
        if (Interlocked.CompareExchange(ref _lastFlushTicks, now, previous) != previous)
            return;

        var (sentLines, sentBytes, receivedLines, receivedBytes, sendErrors, budgetDrops) = TakeSample();
        log.Information(
            "[NetTraffic] PERF role={Role} sentLines={SentLines} sentBytes={SentBytes} receivedLines={ReceivedLines} receivedBytes={ReceivedBytes} sendErrors={SendErrors} budgetDrops={BudgetDrops}",
            role ?? string.Empty,
            sentLines,
            sentBytes,
            receivedLines,
            receivedBytes,
            sendErrors,
            budgetDrops);
    }

    internal (long SentLines, long SentBytes, long ReceivedLines, long ReceivedBytes, long SendErrors, long BudgetDrops) TakeSample() =>
        (Interlocked.Exchange(ref _sentLines, 0),
         Interlocked.Exchange(ref _sentBytes, 0),
         Interlocked.Exchange(ref _receivedLines, 0),
         Interlocked.Exchange(ref _receivedBytes, 0),
         Interlocked.Exchange(ref _sendErrors, 0),
         Interlocked.Exchange(ref _budgetDrops, 0));
}
