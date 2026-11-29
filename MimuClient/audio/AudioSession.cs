using System.Collections.Concurrent;
using System.Data;
using System.Net;
using Common.Logging.Simple;
using OpenTK.Audio.OpenAL;
using Org.BouncyCastle.Pqc.Crypto.Saber;
using SIPSorcery.Media;
using SIPSorcery.Net;
using Concentus;
using Concentus.Enums;

namespace LocalMimu.Models;

public class AudioSession : IDisposable
{
    public const int SampleRate = 48000;
    public const int FrameSamples = 960;
    public const int BufferCount = 8;
    volatile bool IsMuted;
    public readonly RTCPeerConnection _rtcConn;
    public readonly ConcurrentQueue<byte[]> _incomingQueue = new();
    public readonly CancellationTokenSource _cts = new();
    private Thread? _workThread { get; set; }
    int _disposed;

    public AudioSession(RTCPeerConnection rtcPeer)
    {
        _rtcConn = rtcPeer;
        _rtcConn.OnRtpPacketReceived += OnRtpPacketReceived;
    }
    public void Start()
    {
        _workThread = new Thread(AudioWorkerLoop) { IsBackground = true, Name = "MimuAudio" };
        _workThread.Start();
    }
    public void SetMute(bool muted)
    {
        IsMuted = muted;
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _rtcConn.OnRtpPacketReceived -= OnRtpPacketReceived;
        _cts.Cancel();
    }

    private void OnRtpPacketReceived(IPEndPoint rem, SDPMediaTypesEnum media, RTPPacket packet)
    {
        Console.WriteLine($"[AUDIO RTP] media={media}, len={packet.Payload?.Length}");
        if (media != SDPMediaTypesEnum.audio || packet.Payload == null || packet.Payload.Length == 0)
        {
            return;
        }
        if (_incomingQueue.Count > 25)
        {
            _incomingQueue.TryDequeue(out _);
        }
        _incomingQueue.Enqueue(packet.Payload.ToArray());
    }
    private void AudioWorkerLoop()
    {
        try
        {

            ALDevice playbackDevice = ALC.OpenDevice(null);
            ALContext context = ALContext.Null;
            int source = 0;
            int[] allBuffers = Array.Empty<int>();
            Queue<int> freeBuffers = new();

            if (playbackDevice != ALDevice.Null)
            {
                context = ALC.CreateContext(playbackDevice, (int[])null!);
                ALC.MakeContextCurrent(context);
                source = AL.GenSource();
                allBuffers = AL.GenBuffers(BufferCount);
                foreach (int id in allBuffers)
                {
                    freeBuffers.Enqueue(id);
                }
            }
            ALCaptureDevice captureDevice = ALC.CaptureOpenDevice(null, SampleRate, ALFormat.Mono16, FrameSamples * 10);
            if (captureDevice != ALCaptureDevice.Null)
            {
                ALC.CaptureStart(captureDevice);
            }
            try
            {
                byte[] encodedRtp = new byte[FrameSamples];

                var encoder = OpusCodecFactory.CreateEncoder(SampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
                encoder.Bitrate = 32000;
                var decoder = OpusCodecFactory.CreateDecoder(SampleRate, 1);

                short[] micPcm = new short[FrameSamples];
                byte[] opusOutBuffer = new byte[512];
                short[] playPcm = new short[FrameSamples];
                Console.WriteLine($"[AUDIO] Старт петли! Play={playbackDevice != ALDevice.Null}, Mic={captureDevice != ALCaptureDevice.Null}");
                while (!_cts.IsCancellationRequested)
                {
                    bool didWork = false;
                    if (captureDevice != ALCaptureDevice.Null)
                    {
                        ALC.GetInteger(captureDevice, AlcGetInteger.CaptureSamples, 1, out int availableSamples);
                        if (availableSamples >= FrameSamples)
                        {
                            ALC.CaptureSamples(captureDevice, micPcm, FrameSamples);
                            if (IsMuted) Array.Clear(micPcm, 0, FrameSamples);
                            int encodedLen = encoder.Encode(micPcm.AsSpan(), FrameSamples, opusOutBuffer.AsSpan(), opusOutBuffer.Length);
                            _rtcConn.SendAudio((uint)FrameSamples, opusOutBuffer.AsSpan(0, encodedLen).ToArray());
                            didWork = true;
                        }
                    }
                    if (playbackDevice != ALDevice.Null)
                    {
                        AL.GetSource(source, ALGetSourcei.BuffersProcessed, out int processed);
                        while (processed-- > 0)
                        {
                            int unqueuedBufId = AL.SourceUnqueueBuffer(source);
                            freeBuffers.Enqueue(unqueuedBufId);
                        }
                    }
                    while (freeBuffers.Count > 0 && _incomingQueue.TryDequeue(out byte[]? payload))
                    {
                        int decodedSamples = decoder.Decode(payload.AsSpan(), playPcm.AsSpan(), FrameSamples, false);
                        int bufId = freeBuffers.Dequeue();

                        AL.BufferData(bufId, ALFormat.Mono16, playPcm, SampleRate);
                        AL.SourceQueueBuffer(source, bufId);
                        didWork = true;

                        AL.GetSource(source, ALGetSourcei.SourceState, out int state);
                        if ((ALSourceState)state != ALSourceState.Playing)
                        {
                            AL.SourcePlay(source);
                        }

                    }

                    if (!didWork)
                    {
                        Thread.Sleep(5);
                    }

                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Не удалось отправить аудио в поток. {ex.Message}");
            }
            finally
            {
                if (captureDevice != ALCaptureDevice.Null)
                {
                    ALC.CaptureStop(captureDevice);
                    ALC.CaptureCloseDevice(captureDevice);
                }
                if (playbackDevice != ALDevice.Null)
                {
                    AL.SourceStop(source);
                    AL.DeleteSource(source);
                    if (allBuffers.Length > 0) AL.DeleteBuffers(allBuffers);
                    ALC.MakeContextCurrent(ALContext.Null);
                    if (context != ALContext.Null) ALC.DestroyContext(context);
                    ALC.CloseDevice(playbackDevice);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Не удалось выбрать устройство/Установить соединение между ядром и устройством. {ex.Message}");
            return;
        }
    }
}