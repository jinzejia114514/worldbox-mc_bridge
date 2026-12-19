using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FMOD;
using FMOD.Studio;
using FMODUnity;
using UnityEngine;
using WbMcBridge;

/// <summary>
/// 从 WorldBox 正在播放的 FMOD 事件里实时截取 PCM。
///
/// 不是事件名映射：每个 event:/SFX/UNITS/... 由本类自己创建 EventInstance、启动，
/// 再把一个只读旁路的 DSP 挂到它的 ChannelGroup 上。DSP 在 FMOD 混音线程把浮点样本
/// 下混成单声道 s16le，写入每个流的环形缓冲；Unity 主线程的 Pump() 再把 PCM 切成
/// 小包发布。MC 连接线程按距离筛选后用 wbmc:sound 转发，Fabric 客户端直接送入声卡。
/// 非插件客户端仍由 WbCreatureSounds 的旧映射发原版 sound_effect。
/// </summary>
public static class WbAudioStreams
{
    public const int KindStart = 1;
    public const int KindChunk = 2;
    public const int KindEnd = 3;
    public const int ChunkBytes = 1920; // 48 kHz 单声道 s16 下约 20 ms

    private const int MaxStreams = 24;
    private const int RingBytes = 64 * 1024;
    private const int PacketCapacity = 4096;
    private const long TailMs = 80L;
    private const int FaderIndex = -2; // FMOD_CHANNELCONTROL_DSP_FADER：所有事件 DSP 之后、推子之前

    public sealed class Packet
    {
        public long Seq;
        public int Kind;
        public int StreamId;
        public int SampleRate;
        public long ActorId;
        public float X;
        public float Y;
        public byte[] Pcm;
    }

    private sealed class PcmRing
    {
        private readonly byte[] _data = new byte[RingBytes];
        private int _read;
        private int _write;
        private int _count;

        public int Count
        {
            get { lock (this) return _count; }
        }

        public bool Write(byte[] source, int count)
        {
            if (count <= 0)
            {
                return true;
            }
            lock (this)
            {
                if (count > _data.Length - _count)
                {
                    return false;
                }
                int first = Math.Min(count, _data.Length - _write);
                Array.Copy(source, 0, _data, _write, first);
                if (first < count)
                {
                    Array.Copy(source, first, _data, 0, count - first);
                }
                _write = (_write + count) % _data.Length;
                _count += count;
                return true;
            }
        }

        public int Read(byte[] destination, int max)
        {
            lock (this)
            {
                int count = Math.Min(max, _count);
                if (count <= 0)
                {
                    return 0;
                }
                int first = Math.Min(count, _data.Length - _read);
                Array.Copy(_data, _read, destination, 0, first);
                if (first < count)
                {
                    Array.Copy(_data, 0, destination, first, count - first);
                }
                _read = (_read + count) % _data.Length;
                _count -= count;
                return count;
            }
        }
    }

    private sealed class Capture
    {
        public EventInstance Instance;
        public ChannelGroup Group;
        public DSP Dsp;
        public int StreamId;
        public int SampleRate;
        public float X;
        public float Y;
        public long ActorId;
        public PcmRing Ring = new PcmRing();
        public GCHandle Handle;
        public long FreeAt;
        public float[] Scratch = new float[8192];
        public float[] Mix = new float[2048];
        public float[] Silence = new float[8192];
        public byte[] Mono = new byte[4096];
        public long StartedAt;
        public long LastSignalAt;
        public volatile bool HasSignal;
        public long StoppedAt;
    }

    private static readonly DSP_READ_CALLBACK ReadCallback = OnRead;

    private static readonly object Gate = new object();
    private static readonly List<Capture> Captures = new List<Capture>();
    private static readonly List<Capture> PendingFree = new List<Capture>();
    private static readonly Dictionary<IntPtr, Capture> ByDsp = new Dictionary<IntPtr, Capture>();
    private static int _nextStreamId = 1;
    private static int _sampleRate;

    private static readonly object PacketGate = new object();
    private static readonly Packet[] Packets = new Packet[PacketCapacity];
    private static long _nextSeq;
    private static bool _loggedStart;
    private static bool _loggedError;
    private static bool _loggedChunk;
    private static bool _loggedMax;
    private static int _finishedLogs;

    public static long Latest
    {
        get { lock (PacketGate) return _nextSeq - 1; }
    }

    /// <summary>
    /// 主线程调用：为一次单位音效自己创建并启动事件实例。返回 true 表示调用方必须跳过
    /// 原版 PlayOneShot（实例已经在播）；返回 false 表示创建失败，让原版照常播放。
    /// </summary>
    public static bool TryPlay(GUID guid, Vector3 position, long actorId, out EventInstance result)
    {
        result = default(EventInstance);
        if (!McEntitySync.AnyLiveViewers)
        {
            return false;
        }
        bool full;
        lock (Gate)
        {
            full = Captures.Count >= MaxStreams;
        }
        if (full)
        {
            // 先把已经停止/超时的流收尾，避免旧流占满并发槽后所有新音效都进不来。
            Pump();
            lock (Gate)
            {
                if (Captures.Count >= MaxStreams)
                {
                    if (!_loggedMax)
                    {
                        _loggedMax = true;
                        Main.Log("[sound] PCM capture limit reached: " + Captures.Count + " active");
                    }
                    return false;
                }
            }
        }

        EventInstance instance = default(EventInstance);
        try
        {
            instance = RuntimeManager.CreateInstance(guid);
            ATTRIBUTES_3D attributes = new ATTRIBUTES_3D
            {
                position = new VECTOR { x = position.x, y = position.y, z = position.z },
                forward = new VECTOR { x = 0f, y = 0f, z = 1f },
                up = new VECTOR { x = 0f, y = 1f, z = 0f },
            };
            // 捕获实例放在 WorldBox 监听器位置，避开 WorldBox 相机的 3D 距离衰减/虚拟化；
            // 否则单位不在 WorldBox 镜头附近时读回来的是静音。MC 客户端侧仍按距离筛选/播放。
            try
            {
                ATTRIBUTES_3D listener;
                if (RuntimeManager.StudioSystem.getListenerAttributes(0, out listener) == RESULT.OK)
                {
                    attributes = listener;
                }
            }
            catch
            {
            }
            instance.set3DAttributes(attributes);
            RESULT started = instance.start();
            if (started != RESULT.OK)
            {
                LogOnce("start failed: " + started);
                try { instance.release(); } catch { }
                return false;
            }
            // start() 只把命令排进 Studio 队列；先冲刷命令，下面的 getChannelGroup 才能拿到有效组。
            try { RuntimeManager.StudioSystem.flushCommands(); } catch { }
        }
        catch (Exception e)
        {
            LogOnce("create/start failed: " + e.Message);
            if (instance.handle != IntPtr.Zero)
            {
                try { instance.release(); } catch { }
            }
            return false;
        }

        result = instance;
        try
        {
            if (!Attach(instance, position.x, position.y, actorId))
            {
                // 事件已经在播；像原版 PlayOneShot 一样只释放我们持有的句柄。
                try { instance.release(); } catch { }
            }
        }
        catch (Exception e)
        {
            LogOnce("attach failed: " + e.Message);
            try { instance.release(); } catch { }
        }
        return true;
    }

    private static bool Attach(EventInstance instance, float x, float y, long actorId)
    {
        ChannelGroup group;
        if (instance.getChannelGroup(out group) != RESULT.OK || group.handle == IntPtr.Zero)
        {
            LogOnce("channel group unavailable");
            return false;
        }

        int streamId;
        lock (Gate)
        {
            if (Captures.Count >= MaxStreams)
            {
                return false;
            }
            streamId = _nextStreamId++;
            if (_nextStreamId <= 0)
            {
                _nextStreamId = 1;
            }
        }

        Capture capture = new Capture
        {
            Group = group,
            StreamId = streamId,
            SampleRate = CurrentSampleRate(),
            ActorId = actorId,
            StartedAt = WbClock.Ms,
            X = x,
            Y = y,
        };
        capture.Handle = GCHandle.Alloc(capture);

        DSP dsp;
        if (!CreateDsp(GCHandle.ToIntPtr(capture.Handle), out dsp))
        {
            FreeHandle(capture);
            return false;
        }
        capture.Dsp = dsp;
        capture.Instance = instance;

        // 先登记再 addDSP，混音线程第一次回调就能找到采集器。
        lock (Gate)
        {
            Captures.Add(capture);
            ByDsp[dsp.handle] = capture;
        }

        RESULT added = group.addDSP(FaderIndex, dsp);
        if (added != RESULT.OK)
        {
            lock (Gate)
            {
                Captures.Remove(capture);
                ByDsp.Remove(dsp.handle);
            }
            try { dsp.release(); } catch { }
            FreeHandle(capture);
            LogOnce("addDSP " + added);
            return false;
        }

        Publish(new Packet
        {
            Kind = KindStart,
            StreamId = capture.StreamId,
            SampleRate = capture.SampleRate,
            ActorId = capture.ActorId,
            X = capture.X,
            Y = capture.Y,
        });
        if (!_loggedStart)
        {
            _loggedStart = true;
            Main.Log("[sound] live FMOD PCM capture started at " + capture.SampleRate + " Hz");
        }
        return true;
    }

    private static bool CreateDsp(IntPtr userdata, out DSP dsp)
    {
        dsp = default(DSP);
        try
        {
            DSP_DESCRIPTION description = new DSP_DESCRIPTION
            {
                pluginsdkversion = (uint)FMOD.VERSION.number,
                version = 1,
                numinputbuffers = 1,
                numoutputbuffers = 1,
                read = ReadCallback,
                userdata = userdata,
                name = new byte[32],
            };
            byte[] name = Encoding.ASCII.GetBytes("wbmc-pcm-tap");
            Buffer.BlockCopy(name, 0, description.name, 0, Math.Min(name.Length, description.name.Length));
            RESULT result = RuntimeManager.CoreSystem.createDSP(ref description, out dsp);
            if (result != RESULT.OK || dsp.handle == IntPtr.Zero)
            {
                LogOnce("createDSP " + result);
                dsp = default(DSP);
                return false;
            }
            return true;
        }
        catch (Exception e)
        {
            LogOnce("createDSP threw: " + e.Message);
            dsp = default(DSP);
            return false;
        }
    }

    private static RESULT OnRead(ref DSP_STATE state, IntPtr inbuffer, IntPtr outbuffer,
        uint length, int inchannels, ref int outchannels)
    {
        outchannels = inchannels;
        Capture capture = null;
        try
        {
            // DSP_DESCRIPTION.userdata 必须通过 DSP_STATE.functions.getuserdata 取回；
            // state.plugindata 初始为空，state.instance 也不是 DSP.handle。
            if (state.functions != IntPtr.Zero)
            {
                DSP_STATE_FUNCTIONS functions = (DSP_STATE_FUNCTIONS)Marshal.PtrToStructure(
                    state.functions, typeof(DSP_STATE_FUNCTIONS));
                if (functions.getuserdata != null)
                {
                    IntPtr userData;
                    if (functions.getuserdata(ref state, out userData) == RESULT.OK && userData != IntPtr.Zero)
                    {
                        GCHandle handle = GCHandle.FromIntPtr(userData);
                        capture = handle.Target as Capture;
                    }
                }
            }
        }
        catch
        {
            // 回退到 plugindata / 句柄字典；无论哪种都只读旁路，不阻断原始音频。
        }
        if (capture == null)
        {
            try
            {
                if (state.plugindata != IntPtr.Zero)
                {
                    GCHandle handle = GCHandle.FromIntPtr(state.plugindata);
                    capture = handle.Target as Capture;
                }
            }
            catch
            {
            }
        }
        if (capture == null)
        {
            lock (Gate)
            {
                ByDsp.TryGetValue(state.instance, out capture);
            }
        }
        try
        {
            if (capture == null)
            {
                PassThrough(inbuffer, outbuffer, (int)length, inchannels);
            }
            else
            {
                ReadCapture(capture, (int)length, inbuffer, outbuffer, inchannels);
            }
        }
        catch
        {
            try { PassThrough(inbuffer, outbuffer, (int)length, inchannels); } catch { }
        }
        return RESULT.OK;
    }

    private static void PassThrough(IntPtr input, IntPtr output, int frames, int channels)
    {
        if (frames <= 0 || channels <= 0 || input == IntPtr.Zero || output == IntPtr.Zero || input == output)
        {
            return;
        }
        int samples = frames * channels;
        float[] scratch = new float[samples];
        Marshal.Copy(input, scratch, 0, samples);
        Marshal.Copy(scratch, 0, output, samples);
    }

    private static void ReadCapture(Capture capture, int frames, IntPtr input, IntPtr output, int channels)
    {
        if (frames <= 0 || channels <= 0 || input == IntPtr.Zero)
        {
            return;
        }
        int samples = frames * channels;
        if (capture.Scratch.Length < samples)
        {
            Array.Resize(ref capture.Scratch, samples);
        }
        Marshal.Copy(input, capture.Scratch, 0, samples);
        if (output != IntPtr.Zero)
        {
            // 已把输入拷到 Scratch；输出清零，阻止捕获实例在 WorldBox 本地再放一遍造成回声。
            if (capture.Silence.Length < samples)
            {
                Array.Resize(ref capture.Silence, samples);
            }
            Marshal.Copy(capture.Silence, 0, output, samples);
        }

        if (capture.Mix.Length < frames)
        {
            Array.Resize(ref capture.Mix, frames);
        }
        float scale = 32767f / channels;
        for (int i = 0; i < frames; i++)
        {
            float sum = 0f;
            int offset = i * channels;
            for (int c = 0; c < channels; c++)
            {
                sum += capture.Scratch[offset + c];
            }
            capture.Mix[i] = sum * scale;
        }

        int bytes = frames * 2;
        if (capture.Mono.Length < bytes)
        {
            Array.Resize(ref capture.Mono, bytes);
        }
        bool signal = false;
        for (int i = 0; i < frames; i++)
        {
            float value = capture.Mix[i];
            if (value > 32767f)
            {
                value = 32767f;
            }
            else if (value < -32768f)
            {
                value = -32768f;
            }
            int sample = (int)value;
            if ((sample > 1 || sample < -1) && !signal)
            {
                signal = true;
            }
            capture.Mono[i * 2] = (byte)sample;
            capture.Mono[i * 2 + 1] = (byte)(sample >> 8);
        }
        if (signal)
        {
            capture.HasSignal = true;
            Interlocked.Exchange(ref capture.LastSignalAt, WbClock.Ms);
        }
        capture.Ring.Write(capture.Mono, bytes);
    }

    private static void FreeHandle(Capture capture)
    {
        if (capture.Handle.IsAllocated)
        {
            try { capture.Handle.Free(); } catch { }
        }
    }

    private static void DeferFree(Capture capture)
    {
        capture.FreeAt = WbClock.Ms + 500L;
        lock (Gate)
        {
            PendingFree.Add(capture);
        }
    }

    private static void FreeExpiredHandles(long now)
    {
        lock (Gate)
        {
            for (int i = PendingFree.Count - 1; i >= 0; i--)
            {
                Capture capture = PendingFree[i];
                if (capture.FreeAt > now)
                {
                    continue;
                }
                PendingFree.RemoveAt(i);
                FreeHandle(capture);
            }
        }
    }

    /// <summary>Unity 主线程每帧调用：把环形缓冲切成包，并在事件真正停止后收尾。</summary>
    public static void Pump()
    {
        long now = WbClock.Ms;
        FreeExpiredHandles(now);
        Capture[] captures;
        lock (Gate)
        {
            if (Captures.Count == 0)
            {
                return;
            }
            captures = Captures.ToArray();
        }
        byte[] scratch = null;
        for (int i = 0; i < captures.Length; i++)
        {
            Capture capture = captures[i];
            if (scratch == null)
            {
                scratch = new byte[ChunkBytes];
            }
            Drain(capture, scratch, false);
            bool stopped = false;
            try
            {
                PLAYBACK_STATE state;
                if (capture.Instance.getPlaybackState(out state) == RESULT.OK
                    && state == PLAYBACK_STATE.STOPPED)
                {
                    stopped = true;
                }
            }
            catch
            {
                stopped = true;
            }
            if (!stopped)
            {
                long lastSignal = Interlocked.Read(ref capture.LastSignalAt);
                // FMOD 的播放状态在部分事件上会滞留；用“超过 400ms 没有新样本”或
                // 静音流/超长流兜底收尾，避免并发槽被旧流占满后后续声音全部消失。
                if (capture.HasSignal)
                {
                    stopped = now - lastSignal >= 400L;
                }
                else
                {
                    stopped = now - capture.StartedAt >= 1500L;
                }
                if (!stopped && now - capture.StartedAt >= 8000L)
                {
                    stopped = true;
                }
            }
            if (!stopped)
            {
                continue;
            }
            if (capture.StoppedAt == 0L)
            {
                capture.StoppedAt = now;
                continue;
            }
            if (now - capture.StoppedAt < TailMs)
            {
                continue;
            }
            Drain(capture, scratch, true);
            Finish(capture);
        }
    }

    private static void Drain(Capture capture, byte[] scratch, bool final)
    {
        while (true)
        {
            int count = capture.Ring.Count;
            if (count <= 0)
            {
                return;
            }
            if (!final && count < ChunkBytes)
            {
                return;
            }
            int read = capture.Ring.Read(scratch, Math.Min(scratch.Length, count));
            if (read <= 0)
            {
                return;
            }
            byte[] pcm = new byte[read];
            Buffer.BlockCopy(scratch, 0, pcm, 0, read);
            if (!_loggedChunk)
            {
                _loggedChunk = true;
                int peak = 0;
                for (int k = 0; k + 1 < read; k += 2)
                {
                    int v = (short)(pcm[k] | (pcm[k + 1] << 8));
                    int a = v < 0 ? -v : v;
                    if (a > peak)
                    {
                        peak = a;
                    }
                }
                Main.Log("[sound] first PCM chunk produced: " + read + " bytes, peak=" + peak);
            }
            Publish(new Packet
            {
                Kind = KindChunk,
                StreamId = capture.StreamId,
                Pcm = pcm,
            });
        }
    }

    private static void Finish(Capture capture)
    {
        lock (Gate)
        {
            if (!Captures.Remove(capture))
            {
                return;
            }
            ByDsp.Remove(capture.Dsp.handle);
        }
        try { capture.Group.removeDSP(capture.Dsp); } catch { }
        try { capture.Dsp.release(); } catch { }
        try { capture.Instance.release(); } catch { }
        if (_finishedLogs < 8)
        {
            _finishedLogs++;
            Main.Log("[sound] PCM stream " + capture.StreamId + " finished after "
                + (WbClock.Ms - capture.StartedAt) + " ms");
        }
        DeferFree(capture);
        Publish(new Packet { Kind = KindEnd, StreamId = capture.StreamId });
    }

    /// <summary>世界切换/卸载时立即结束所有流；先发 End，客户端播放线程会自然收尾。</summary>
    public static void Clear()
    {
        Capture[] captures;
        lock (Gate)
        {
            if (Captures.Count == 0)
            {
                return;
            }
            captures = Captures.ToArray();
            Captures.Clear();
            ByDsp.Clear();
        }
        for (int i = 0; i < captures.Length; i++)
        {
            Capture capture = captures[i];
            try { capture.Group.removeDSP(capture.Dsp); } catch { }
            try { capture.Dsp.release(); } catch { }
            try { capture.Instance.release(); } catch { }
            DeferFree(capture);
            Publish(new Packet { Kind = KindEnd, StreamId = capture.StreamId });
        }
    }

    /// <summary>连接线程取 cursor 之后的包；cursor 是上一条已消费的序号。</summary>
    public static void ReadAfter(ref long cursor, List<Packet> destination, int max)
    {
        if (destination == null || max <= 0)
        {
            return;
        }
        lock (PacketGate)
        {
            if (cursor < -1L)
            {
                // 新会话首次读取从最新一条之后开始，不回放连接前的历史音频。
                cursor = _nextSeq - 1L;
                return;
            }
            long first = Math.Max(cursor + 1L, _nextSeq - PacketCapacity);
            long end = Math.Min(_nextSeq, first + max);
            for (long seq = first; seq < end; seq++)
            {
                Packet packet = Packets[seq % PacketCapacity];
                if (packet != null && packet.Seq == seq)
                {
                    destination.Add(packet);
                }
            }
            cursor = end - 1L;
        }
    }

    private static void Publish(Packet packet)
    {
        lock (PacketGate)
        {
            packet.Seq = _nextSeq++;
            Packets[packet.Seq % PacketCapacity] = packet;
        }
    }

    private static int CurrentSampleRate()
    {
        if (_sampleRate > 0)
        {
            return _sampleRate;
        }
        try
        {
            SPEAKERMODE mode;
            int raw;
            int rate;
            if (RuntimeManager.CoreSystem.getSoftwareFormat(out rate, out mode, out raw) == RESULT.OK
                && rate >= 8000 && rate <= 192000)
            {
                _sampleRate = rate;
                return rate;
            }
        }
        catch
        {
            // 取不到就按最常用的 48 kHz 下发；客户端会按收到自己的包头采样率建声卡线。
        }
        _sampleRate = 48000;
        return _sampleRate;
    }

    private static void LogOnce(string message)
    {
        if (_loggedError)
        {
            return;
        }
        _loggedError = true;
        Main.Log("[sound] PCM capture unavailable: " + message);
    }
}
