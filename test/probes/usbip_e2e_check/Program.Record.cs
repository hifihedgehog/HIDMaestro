// A recording from the composite's microphone against the clock: how much
// sound arrives, when Windows says each packet was recorded, and how long a
// file is that Windows' own recording path writes. Windows works out the age
// of the sound from the start frame a transfer reports and the root hub's bus
// time, and a program that takes its times from there writes an empty file
// when the two are on different clocks.
//
// --record [seconds] runs it alone, for ten seconds unless told otherwise.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

using HIDMaestro;

using NAudio.CoreAudioApi;

using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

internal static partial class Program
{
    static int RecordLive(int seconds)
    {
        Console.WriteLine($"=== a {seconds} s recording from dualsense-composite's microphone ===");
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        using var c = ctx.CreateController(ctx.GetProfile("dualsense-composite")!, null, HMBackend.Usbip);
        MMDevice? capture = null;
        for (int i = 0; i < 150 && capture == null; i++) { Thread.Sleep(100); capture = FindEndpoint(DataFlow.Capture, "Wireless Controller"); }
        Check("the microphone appeared", capture != null, capture?.FriendlyName ?? "none");
        if (capture != null) RecordingLength(c, capture, seconds);
        Console.WriteLine($"\n=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;
    }

    /// <summary>Records <paramref name="seconds"/> of a tone the program
    /// feeds: through WASAPI, packet by packet with its times, and at the
    /// same time through MediaCapture into a WAV file in memory, the way
    /// Windows' Sound Recorder records.</summary>
    static void RecordingLength(HMController c, MMDevice capture, int seconds)
    {
        Console.WriteLine($"\n-- A recording of {seconds} s --");
        bool feeding = true;
        long longestPause = 0;
        var feeder = new Thread(() =>
        {
            var block = new byte[192 * 4];
            for (int i = 0; i < block.Length; i += 4)
            {
                short v = i / 4 / 24 % 2 == 0 ? (short)8000 : (short)-8000;
                BitConverter.TryWriteBytes(block.AsSpan(i), v);
                BitConverter.TryWriteBytes(block.AsSpan(i + 2), v);
            }
            // 100 ms stay ahead of the host, so only a pause of this thread
            // longer than that leaves a gap of the feed's own.
            long before = Stopwatch.GetTimestamp();
            while (Volatile.Read(ref feeding))
            {
                while (c.UsbAudio!.Microphone.BufferedBytes < 100 * 192 && c.UsbAudio.Microphone.Submit(block) > 0) { }
                Thread.Sleep(3);
                long now = Stopwatch.GetTimestamp();
                Volatile.Write(ref longestPause, Math.Max(Volatile.Read(ref longestPause), now - before));
                before = now;
            }
        }) { IsBackground = true };
        feeder.Start();
        // Windows works out a packet's time in the kernel. In a virtual
        // machine the kernel's time and the performance counter a program
        // reads can lie hours apart, so a packet that is young on either one
        // is young, and in Windows Sandbox the ages are compared with each
        // other.
        static double Now100ns() => Stopwatch.GetTimestamp() * (1e7 / Stopwatch.Frequency);
        static double Interrupt100ns() { QueryInterruptTime(out ulong t); return t; }

        double fileSeconds = -1;
        string fileNote = "";
        var file = new Thread(() =>
        {
            try
            {
                using var media = new MediaCapture();
                media.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    StreamingCaptureMode = StreamingCaptureMode.Audio,
                    MediaCategory = MediaCategory.Media,
                    AudioDeviceId = $@"\\?\SWD#MMDEVAPI#{capture.ID}#{{2eef81be-33fa-4800-9670-1cd474972c3f}}",
                }).AsTask().Wait();
                using var stream = new InMemoryRandomAccessStream();
                media.StartRecordToStreamAsync(MediaEncodingProfile.CreateWav(AudioEncodingQuality.High), stream).AsTask().Wait();
                Thread.Sleep(seconds * 1000);
                media.StopRecordAsync().AsTask().Wait();
                stream.Seek(0);
                using var read = stream.AsStreamForRead();
                fileSeconds = WavSeconds(read);
            }
            catch (Exception e) { fileNote = (e is AggregateException a ? a.InnerException ?? e : e).Message; }
        }) { IsBackground = true };
        file.SetApartmentState(ApartmentState.MTA);
        file.Start();

        var client = capture.AudioClient;
        client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, 2_000_000, 0, client.MixFormat, Guid.Empty);
        int rate = client.MixFormat.SampleRate;
        var packets = client.AudioCaptureClient;
        long frames = 0, count = 0, badTime = 0;
        double first = 0, last = 0, youngest = double.MaxValue, oldest = double.MinValue, youngestI = double.MaxValue, oldestI = double.MinValue;
        // Where the tone goes silent, and where Windows closes the stream.
        var gaps = new System.Collections.Generic.List<string>();
        var closed = new System.Collections.Generic.List<string>();
        long at0 = -1, position = 0, silent = 0, longestGap = 0;
        bool floats = client.MixFormat.BitsPerSample == 32;
        int channels = client.MixFormat.Channels;
        void EndGap()
        {
            if (silent >= rate / 50) { gaps.Add(FormattableString.Invariant($"{silent * 1000.0 / rate:F0} ms at {(position - silent) / (double)rate:F2} s")); longestGap = Math.Max(longestGap, silent); }
            silent = 0;
        }
        float[] sound = [];
        void Listen(IntPtr data, int n, AudioClientBufferFlags flags)
        {
            if (sound.Length < n * channels) sound = new float[n * channels];
            if (floats) System.Runtime.InteropServices.Marshal.Copy(data, sound, 0, n * channels);
            else for (int i = 0; i < n; i++) sound[i * channels] = System.Runtime.InteropServices.Marshal.ReadInt16(data, i * channels * 2);
            for (int i = 0; i < n; i++, position++)
            {
                bool quiet = (flags & AudioClientBufferFlags.Silent) != 0 || Math.Abs(sound[i * channels]) < 1e-5f;
                if (!quiet) { if (at0 < 0) at0 = position; EndGap(); }
                else if (at0 >= 0) silent++;
            }
        }
        var clock = new Stopwatch();
        void Stream(HMMicrophoneInput _, bool open) { if (!open && clock.IsRunning) lock (closed) closed.Add(FormattableString.Invariant($"{clock.Elapsed.TotalSeconds:F2} s")); }
        c.UsbAudio!.Microphone.StreamingChanged += Stream;
        client.Start();
        clock.Start();
        while (clock.Elapsed.TotalSeconds < seconds + 0.2)
        {
            Thread.Sleep(5);
            while (packets.GetNextPacketSize() > 0)
            {
                IntPtr data = packets.GetBuffer(out int n, out var flags, out _, out long at);
                Listen(data, n, flags);
                double age = (Now100ns() - at) / 1e4, ageI = (Interrupt100ns() - at) / 1e4;
                packets.ReleaseBuffer(n);
                frames += n;
                if ((flags & AudioClientBufferFlags.TimestampError) != 0) { badTime++; continue; }
                if (count++ == 0) first = at;
                last = at;
                youngest = Math.Min(youngest, age);
                oldest = Math.Max(oldest, age);
                youngestI = Math.Min(youngestI, ageI);
                oldestI = Math.Max(oldestI, ageI);
            }
        }
        clock.Stop();
        EndGap();
        client.Stop();
        file.Join(15_000);
        c.UsbAudio.Microphone.StreamingChanged -= Stream;
        Volatile.Write(ref feeding, false);
        feeder.Join(200);
        double heard = frames / (double)rate, span = (last - first) / 1e7;
        // The margins leave room for a busy machine. Sound on the wrong clock
        // misses them by far: a file of 0.08 s, and packets from seconds to
        // days old.
        Check($"{seconds} s of recording hold {seconds} s of sound", Math.Abs(heard - seconds) < 1.5, $"{heard:F2} s");
        lock (closed)
            Check("Windows keeps the microphone open for the whole recording", closed.Count == 0, closed.Count == 0 ? "" : $"closed {closed.Count} times: {string.Join(", ", closed)}");
        double pause = longestPause * 1000.0 / Stopwatch.Frequency;
        if (at0 < 0)
            Console.WriteLine("  [note] this machine's audio engine hands out silence, so no gap is looked for");
        else if (gaps.Count > 0 && pause > 90)
            Console.WriteLine($"  [note] the thread that feeds the tone stood still for {pause:F0} ms, so gaps are not judged: {string.Join(", ", gaps)}");
        else
            Check("and the tone has no gap", gaps.Count == 0, $"{gaps.Count} gaps of 20 ms or more, the longest {longestGap * 1000.0 / rate:F0} ms, the feed's longest pause {pause:F0} ms{(gaps.Count == 0 ? "" : ": " + string.Join(", ", gaps))}");
        string times = $"{count} packets, {youngest:F1} to {oldest:F1} ms old as they were read, {span:F2} s from the first to the last, {badTime} without a time";
        if (EarlierFilterAnswers() is { } hub)
            Console.WriteLine($"  [note] {hub} runs an earlier usbip-win2 release's filter until it next starts. Its bus time counts calls, so no packet's time is checked: {times}");
        else
            Check("each packet's time is the time it was recorded",
                  count > 0 && badTime == 0 && Math.Abs(span - seconds) < 1.5
                  && ((youngest > -100 && oldest < 2000) || (youngestI > -100 && oldestI < 2000) || (s_sandbox && oldest - youngest < 1500)), times);
        if (fileSeconds < 0 && fileNote.Length > 0)
            Console.WriteLine($"  [note] Windows' recording path is not available to this program here: {fileNote}");
        else
            Check($"the file Windows' own recording path writes is {seconds} s long", Math.Abs(fileSeconds - seconds) < 1.5, $"{fileSeconds:F2} s");
    }

    [System.Runtime.InteropServices.DllImport("kernelbase.dll")]
    static extern void QueryInterruptTime(out ulong interruptTime);

    /// <summary>The USB/IP root hub whose bus time comes from the filter of
    /// an earlier usbip-win2 release, or null. The lowest filter in a hub's
    /// stack answers.</summary>
    static string? EarlierFilterAnswers()
    {
        foreach (var h in RootHubs().Where(h => h.UnderUsbip))
        {
            string? answers = h.Stack.LastOrDefault(d => d.Equals(@"\Driver\HIDMaestroUsbipFilter", StringComparison.OrdinalIgnoreCase)
                                                      || d.Equals(@"\Driver\usbip2_filter", StringComparison.OrdinalIgnoreCase));
            if (answers?.EndsWith("usbip2_filter", StringComparison.OrdinalIgnoreCase) == true && EarlierFilterInstalled()) return h.Id;
        }
        return null;
    }

    /// <summary>True when the usbip2_filter service loads another file than
    /// the pinned release's.</summary>
    static bool EarlierFilterInstalled()
    {
        using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\usbip2_filter");
        if (k?.GetValue("ImagePath") is not string image) return false;
        string file = image.Replace(@"\SystemRoot", Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase);
        string pinned = (string)typeof(HMContext).Assembly.GetType("HIDMaestro.Internal.Usbip.UsbipDriverInstaller", throwOnError: true)!
            .GetMethod("PinnedHubFilterHash", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, null)!;
        return !Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))).Equals(pinned, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The length of a WAV file from its fmt and data chunks. The
    /// data runs to the end of the file where its size was never
    /// written.</summary>
    static double WavSeconds(Stream s)
    {
        using var all = new MemoryStream();
        s.CopyTo(all);
        var b = all.ToArray();
        int perSecond = 0;
        for (int at = 12; at + 8 <= b.Length;)
        {
            uint size = BitConverter.ToUInt32(b, at + 4);
            string id = System.Text.Encoding.ASCII.GetString(b, at, 4);
            if (id == "fmt ") perSecond = BitConverter.ToInt32(b, at + 16);
            if (id == "data") return perSecond == 0 ? -1 : Math.Min(size, (uint)(b.Length - at - 8)) / (double)perSecond;
            at += 8 + (int)Math.Min(size + (size & 1), int.MaxValue / 2);
        }
        return 0;
    }
}
