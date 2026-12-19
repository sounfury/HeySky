// 启动桌面工具，确保单实例运行，并提供不占用麦克风的离线验收入口。
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using NAudio.Wave;

internal static class Program
{
    [STAThread]
    internal static int Main(string[] args)
    {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        if(args.Contains("--locate")) return TaskLocate();
        if(args.Contains("--state")) return Shortcut.ReadState();
        if(args.Length>1 && args[0]=="--check") return Check(args[1..],WakePhrase.Default);
        if(args.Length>2 && args[0]=="--check-phrase") return Check(args[2..],args[1]);
        using var mutex = new Mutex(true, @"Local\HeySky_802A23B7",out bool first);
        if (!first) { MessageBox.Show("嘿 Sky 已在运行，双击托盘中的蓝色声波图标即可打开。","嘿 Sky"); return 0; }
        var app = new Application();
        var panel = new SkyPanel();
        if(args.Contains("--resume") && panel.AllowBoot) panel.Loaded += (_,_)=>panel.StartOnLogin(false);
        else if(args.Contains("--listen") && panel.AllowBoot)
        {
            panel.Loaded += (_,_)=>panel.StartOnLogin();
            panel.ShowActivated=false;
        }
        return app.Run(panel);
    }

    // ===== 私有方法 =====
    private static int TaskLocate() => System.Threading.Tasks.Task.Run(Shortcut.CanLocateButton).GetAwaiter().GetResult()?0:1;
    private static int Check(string[] paths,string phrase)
    {
        try
        {
            int hits = 0;
            foreach(var path in paths)
            {
                using var reader = new WaveFileReader(path);
                var f = reader.WaveFormat;
                if (f.SampleRate!=16000 || f.Channels!=1 || f.BitsPerSample!=16) return 250;
                using var listener = new Listener(1,WakePhrase.Default);
                listener.ReplacePhrase(phrase);
                listener.Heard += ()=>hits++;
                byte[] pcm = new byte[1920];
                int count;
                while((count=reader.Read(pcm,0,pcm.Length))>0) listener.Feed(pcm,count);
                listener.Feed(new byte[32000],32000);
            }
            return hits;
        }
        catch(Exception) { return 251; }
    }
}
