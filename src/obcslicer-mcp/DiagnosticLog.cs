namespace ObcSlicerMcp;

/// <summary>Writes the server's diagnostic lines to stderr on a background thread, so a
/// host that never reads stderr cannot hold up a reply. A write to a pipe whose buffer is
/// full waits until the other end reads: with stderr piped and never read, the server
/// answered three failing calls and held the fourth's reply for good (S21). Lines wait
/// in a bounded queue. A line that finds the queue full is dropped and counted, and the
/// count is written to stderr once the lines ahead of it have gone out.</summary>
public static class DiagnosticLog
{
    /// <summary>Lines that may wait while stderr is blocked, besides the one being written.</summary>
    public const int NCapacity = 64;

    private static readonly object s_oLock = new();
    private static readonly Queue<(TextWriter OWriter, string StrLine)> s_qLines = new();
    private static long s_nDropped;
    private static long s_nUnreported;
    private static TextWriter? s_oDropWriter;
    private static bool s_bWriting;
    private static Thread? s_oThread;

    /// <summary>Lines dropped since the process started.</summary>
    public static long NDropped
    {
        get { lock (s_oLock) return s_nDropped; }
    }

    /// <summary>Queues a line for Console.Error as it is now, and returns at once. False
    /// when the queue was full: the line was dropped and counted.</summary>
    public static bool BPost(string strLine)
    {
        TextWriter oWriter = Console.Error;
        lock (s_oLock)
        {
            if (s_qLines.Count >= NCapacity)
            {
                s_nDropped++;
                s_nUnreported++;
                s_oDropWriter = oWriter;
                return false;
            }
            s_qLines.Enqueue((oWriter, strLine));
            if (s_oThread is null)
            {
                s_oThread = new Thread(Run) { IsBackground = true, Name = "obcslicer-mcp stderr" };
                s_oThread.Start();
            }
            Monitor.PulseAll(s_oLock);
            return true;
        }
    }

    /// <summary>Waits until every queued line, and any count of dropped ones, has been
    /// written. False if that takes longer than the timeout, as it does while stderr is
    /// not being read.</summary>
    public static bool BWaitIdle(TimeSpan tsTimeout)
    {
        long nEnd = Environment.TickCount64 + (long)tsTimeout.TotalMilliseconds;
        lock (s_oLock)
        {
            while (s_bWriting || s_qLines.Count > 0 || s_nUnreported > 0)
            {
                long nLeft = nEnd - Environment.TickCount64;
                if (nLeft <= 0)
                    return false;
                Monitor.Wait(s_oLock, (int)Math.Min(nLeft, int.MaxValue));
            }
            return true;
        }
    }

    private static void Run()
    {
        while (true)
        {
            (TextWriter OWriter, string StrLine)? oNext = null;
            long nUnreported;
            TextWriter? oDropWriter;
            lock (s_oLock)
            {
                s_bWriting = false;
                Monitor.PulseAll(s_oLock);
                while (s_qLines.Count == 0 && s_nUnreported == 0)
                    Monitor.Wait(s_oLock);
                s_bWriting = true;
                nUnreported = s_nUnreported;
                s_nUnreported = 0;
                oDropWriter = s_oDropWriter;
                if (s_qLines.Count > 0)
                    oNext = s_qLines.Dequeue();
            }
            if (nUnreported > 0 && oDropWriter is not null)
                Write(oDropWriter, $"obcslicer-mcp: {nUnreported} diagnostic line(s) dropped: " +
                    $"stderr was not being read and {NCapacity} lines were already waiting.");
            if (oNext is { } o)
                Write(o.OWriter, o.StrLine);
        }
    }

    private static void Write(TextWriter oWriter, string strLine)
    {
        try
        {
            oWriter.WriteLine(strLine);
            oWriter.Flush();
        }
        catch (Exception)
        {
            // stderr is closed or broken; there is nowhere left to report this.
        }
    }
}
