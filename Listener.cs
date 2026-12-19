// 通过本机默认麦克风实时检测唤醒词，只在内存里处理短音频片段。
using System;
using System.IO;
using System.Threading;
using SherpaOnnx;
using NAudio.Wave;

internal sealed class Listener : IDisposable
{
    private KeywordSpotter model;
    private OnlineStream stream;
    private readonly int sensitivity;
    private readonly object sync = new();
    private WaveInEvent? microphone;
    private bool closed;
    private long next;
    private int level;
    internal int Level => Volatile.Read(ref level);
    internal event Action? Heard;
    internal event Action<string>? Failed;

    internal Listener(int sensitivity,string phrase)
    {
        this.sensitivity=sensitivity;
        (model,stream)=CreateDetector(phrase);
    }

    internal void ReplacePhrase(string phrase)
    {
        var replacement=CreateDetector(phrase);
        lock(sync)
        {
            stream.Dispose();
            model.Dispose();
            (model,stream)=replacement;
            next=0;
        }
    }

    internal void Start()
    {
        microphone = new WaveInEvent { DeviceNumber = -1, WaveFormat = new WaveFormat(16000,16,1), BufferMilliseconds = 60, NumberOfBuffers = 4 };
        microphone.DataAvailable += (_, e) => {
            try { Feed(e.Buffer, e.BytesRecorded); }
            catch(Exception ex) { Failed?.Invoke(ex.Message); }
        };
        microphone.RecordingStopped += (_, e) => Failed?.Invoke(e.Exception?.Message ?? "麦克风已断开，请重新开始。");
        microphone.StartRecording();
    }

    // 离线验收和麦克风使用同一条识别路径。
    internal void Feed(byte[] pcm, int count)
    {
        lock(sync)
        {
            if (closed) return;
            var samples = new float[count/2];
            float peak = 0;
            for(int i=0;i<samples.Length;i++)
            {
                samples[i] = BitConverter.ToInt16(pcm,i*2)/32768f;
                peak = Math.Max(peak,Math.Abs(samples[i]));
            }
            Volatile.Write(ref level, (int)Math.Min(100, peak*200));
            stream.AcceptWaveform(16000,samples);
            while(model.IsReady(stream))
            {
                model.Decode(stream);
                if (string.IsNullOrEmpty(model.GetResult(stream).Keyword)) continue;
                model.Reset(stream);
                long now = Environment.TickCount64;
                if(now < next) continue;
                next = now + 4000;
                Heard?.Invoke();
            }
        }
    }

    public void Dispose()
    {
        lock(sync) { if (closed) return; closed = true; }
        microphone?.Dispose();
        stream.Dispose();
        model.Dispose();
    }

    // ===== 私有方法 =====
    private (KeywordSpotter,OnlineStream) CreateDetector(string phrase)
    {
        string content=WakePhrase.Compile(phrase);
        var c = new KeywordSpotterConfig();
        c.ModelConfig.Transducer.Encoder = "model/encoder-epoch-13-avg-2-chunk-8-left-64.onnx";
        c.ModelConfig.Transducer.Decoder = "model/decoder-epoch-13-avg-2-chunk-8-left-64.onnx";
        c.ModelConfig.Transducer.Joiner = "model/joiner-epoch-13-avg-2-chunk-8-left-64.onnx";
        c.ModelConfig.Tokens = "model/tokens.txt";
        c.ModelConfig.NumThreads = 1;
        c.FeatConfig.SampleRate = 16000;
        c.FeatConfig.FeatureDim = 80;
        c.KeywordsScore = new float[]{1f,1.5f,2f}[sensitivity];
        c.KeywordsThreshold = new float[]{.42f,.25f,.12f}[sensitivity];
        c.NumTrailingBlanks = 1;
        foreach(string path in new[]{c.ModelConfig.Transducer.Encoder,c.ModelConfig.Transducer.Decoder,c.ModelConfig.Transducer.Joiner,c.ModelConfig.Tokens})
            if (!File.Exists(path)) throw new IOException("模型文件不完整，请保留 model 文件夹。");
        // 仅传给引擎已校验的音素，避免将用户输入当作模型控制指令。
        c.KeywordsFile = "model/wake-"+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(c.KeywordsFile,content);
            var detector=new KeywordSpotter(c);
            try { return (detector,detector.CreateStream()); }
            catch { detector.Dispose(); throw; }
        }
        finally { File.Delete(c.KeywordsFile); }
    }
}
