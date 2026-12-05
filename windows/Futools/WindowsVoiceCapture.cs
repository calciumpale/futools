using System;
using System.Runtime.InteropServices;

namespace Futools;

// WinMM writes PCM into one bounded memory buffer until release. SAPI receives that finite buffer
// only after the capture device is stopped, since RecognizeAsyncStop can still accept microphone input.
internal sealed class WindowsVoiceCapture : IDisposable
{
    internal const int SampleRate = 16_000;
    internal const int DurationSeconds = 30;
    internal const int BytesPerSecond = SampleRate * sizeof(short);
    private const int Capacity = BytesPerSecond * DurationSeconds;
    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<WaveHeader>();
    private nint device;
    private nint buffer;
    private nint header;
    private bool prepared;

    internal WindowsVoiceCapture()
    {
        var format = new WaveFormat
        {
            FormatTag = 1, Channels = 1, SampleRate = SampleRate, BytesPerSecond = BytesPerSecond,
            BlockAlign = sizeof(short), BitsPerSample = 16,
        };
        Check(waveInOpen(out device, uint.MaxValue, ref format, 0, 0, 0));
        try
        {
            buffer = Marshal.AllocHGlobal(Capacity);
            header = Marshal.AllocHGlobal((int)HeaderSize);
            Marshal.StructureToPtr(new WaveHeader { Data = buffer, BufferLength = Capacity }, header, false);
            Check(waveInPrepareHeader(device, header, HeaderSize));
            prepared = true;
            Check(waveInAddBuffer(device, header, HeaderSize));
            Check(waveInStart(device));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal byte[] Finish()
    {
        if (device == 0) return [];
        try
        {
            Check(waveInReset(device));
            var recorded = Marshal.PtrToStructure<WaveHeader>(header).BytesRecorded;
            if (recorded > Capacity) throw new CaptureFailure();
            var data = new byte[recorded - recorded % sizeof(short)];
            Marshal.Copy(buffer, data, 0, data.Length);
            return data;
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (device != 0)
        {
            _ = waveInReset(device);
            if (prepared && waveInUnprepareHeader(device, header, HeaderSize) == 0) prepared = false;
            if (waveInClose(device) == 0) device = 0;
            // If the driver reports that it still owns a prepared buffer, keep that memory valid.
            if (prepared && device != 0) return;
        }
        if (header != 0) Marshal.FreeHGlobal(header);
        if (buffer != 0) Marshal.FreeHGlobal(buffer);
        header = buffer = 0;
    }

    private static void Check(uint result)
    {
        if (result != 0) throw new CaptureFailure();
    }

    internal sealed class CaptureFailure : Exception { }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort FormatTag, Channels;
        public uint SampleRate, BytesPerSecond;
        public ushort BlockAlign, BitsPerSample, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public nint Data;
        public uint BufferLength, BytesRecorded;
        public nuint User;
        public uint Flags, Loops;
        public nint Next;
        public nuint Reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveInOpen(out nint device, uint id, ref WaveFormat format, nint callback, nuint instance, uint flags);

    [DllImport("winmm.dll")]
    private static extern uint waveInPrepareHeader(nint device, nint header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveInUnprepareHeader(nint device, nint header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveInAddBuffer(nint device, nint header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveInStart(nint device);

    [DllImport("winmm.dll")]
    private static extern uint waveInReset(nint device);

    [DllImport("winmm.dll")]
    private static extern uint waveInClose(nint device);
}
