// 管理窗口与托盘，区分仅测试和正式唤醒，并由用户决定是否登录后监听。
using System;
using System.IO;
using System.Diagnostics;
using System.Media;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using Forms = System.Windows.Forms;

internal partial class SkyPanel : Window
{
    private const string RunKey=@"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string DefaultKey="Ctrl+Shift+Space";
    private readonly string startup="\""+Environment.ProcessPath+"\" --listen";
    private readonly Forms.NotifyIcon tray = new();
    private readonly Forms.ToolStripMenuItem toggle = new("开始监听");
    private readonly DispatcherTimer meterTimer = new(){Interval=TimeSpan.FromMilliseconds(100)};
    private Listener? listener;
    private bool testing;
    private bool resume;
    private CancellationTokenSource? pending;
    private string phrase=WakePhrase.Default;
    internal bool AllowBoot => Boot.IsChecked==true;

    internal SkyPanel()
    {
        InitializeComponent();
        RefreshDevice();
        using(var key = Registry.CurrentUser.OpenSubKey(RunKey))
            Boot.IsChecked = (key?.GetValue("HeySkyLocal") as string)==startup;
        try
        {
            if(File.Exists("settings.txt"))
            {
                var settings=File.ReadAllLines("settings.txt");
                var g=(KeyGesture)new KeyGestureConverter().ConvertFromInvariantString(settings[0])!;
                if(Valid(g.Key,g.Modifiers)) Hotkey.Text=settings[0];
                Sensitivity.SelectedIndex=Math.Clamp(int.Parse(settings[1]),0,2);
                // 原图标模式升级为直接唤起。仅明确选择快捷键时才发送按键。
                if(settings.Length>2 && settings[2]=="keyboard") Mode.SelectedIndex=1;
                if(settings.Length>3)
                {
                    var candidate=WakePhrase.Normalize(settings[3]);
                    WakePhrase.Compile(candidate);
                    phrase=candidate;
                }
            }
        } catch { PhraseStatus.Text="部分设置读取失败，请检查当前唤醒词。"; }
        ShowPhrase();
        Phrase.TextChanged += (_,_)=>{
            ApplyPhrase.IsEnabled=Phrase.Text!=phrase;
            PhraseStatus.Foreground=System.Windows.Media.Brushes.SlateGray;
            PhraseStatus.Text=ApplyPhrase.IsEnabled?"点「应用」立即切换。英文单词之间请留空格。":"支持中文和英文，例如「小爱同学」「Hello Sky」。";
        };
        ApplyPhrase.Click += (_,_)=>ChangePhrase(Phrase.Text);
        ResetPhrase.Click += (_,_)=>ChangePhrase(WakePhrase.Default);
        Phrase.KeyDown += (_,e)=>{ if(e.Key==Key.Enter && ApplyPhrase.IsEnabled){e.Handled=true;ChangePhrase(Phrase.Text);} };
        Hotkey.PreviewKeyDown += RecordKey;
        Hotkey.IsEnabled=Mode.SelectedIndex==1;
        Mode.SelectionChanged += (_,_)=>{ Hotkey.IsEnabled=Mode.SelectedIndex==1; Save(); };
        Launch.Click += async (_,_)=>await Wake();
        Hotkey.GotKeyboardFocus += (_,_)=>Hint.Text="按下与 Skydive 相同的组合键，退格键恢复默认。";
        Sensitivity.SelectionChanged += (_,_)=>Save();
        Boot.Click += (_,_)=>SetBoot();
        Go.Click += (_,_)=>Toggle(false);
        Try.Click += (_,_)=>Toggle(true);
        tray.Icon=System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        tray.Text="嘿 Sky · 已暂停";
        tray.ContextMenuStrip=new Forms.ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("打开面板",null,(_,_)=>Restore());
        tray.ContextMenuStrip.Items.Add(toggle);
        toggle.Click += (_,_)=>Toggle(false);
        tray.ContextMenuStrip.Items.Add("退出",null,(_,_)=>Close());
        tray.DoubleClick += (_,_)=>Restore();
        tray.Visible=true;
        StateChanged += (_,_)=>{ if(WindowState==WindowState.Minimized) Hide(); };
        meterTimer.Tick += (_,_)=>Meter.Value=listener?.Level ?? 0;
        SystemEvents.SessionSwitch += SessionChanged;
        Closed += (_,_)=>{
            SystemEvents.SessionSwitch -= SessionChanged;
            Stop();
            tray.Visible=false;
            tray.Dispose();
        };
    }

    internal void StartOnLogin(bool minimize=true)
    {
        Start(false);
        if (minimize && listener!=null) Hide();
    }

    // ===== 私有方法 =====
    private void SessionChanged(object sender, SessionSwitchEventArgs args)
    {
        Dispatcher.InvokeAsync(()=>{
            if(args.Reason==SessionSwitchReason.SessionLock)
            {
                resume=listener!=null && !testing;
                Stop();
            }
            else if(args.Reason==SessionSwitchReason.SessionUnlock && resume)
            {
                resume=false;
                Start(false);
            }
        });
    }

    private void Restore()
    {
        Show();
        WindowState=WindowState.Normal;
        Activate();
        if(listener==null) RefreshDevice();
    }

    private void SetBoot()
    {
        try
        {
            using var key=Registry.CurrentUser.CreateSubKey(RunKey);
            if(AllowBoot) key.SetValue("HeySkyLocal",startup);
            else if(key.GetValue("HeySkyLocal") as string == startup) key.DeleteValue("HeySkyLocal",false);
            Hint.Text=AllowBoot?"下次登录将启动正式监听。":"已关闭登录后自动监听。";
        }
        catch(Exception ex) { Boot.IsChecked=!AllowBoot; Hint.Text=ex.Message; }
    }

    private void ShowPhrase()
    {
        Phrase.Text=phrase;
        ApplyPhrase.IsEnabled=false;
        ActivePhrase.Text=$"当前唤醒词「{phrase}」";
        tray.Text="嘿 Sky · "+State.Text+" · "+phrase;
    }

    private void ChangePhrase(string raw)
    {
        try
        {
            string candidate=WakePhrase.Normalize(raw);
            if(candidate!=phrase)
            {
                if(listener!=null) listener.ReplacePhrase(candidate);
                else WakePhrase.Compile(candidate);
            }
            phrase=candidate;
            ShowPhrase();
            bool saved=Save();
            PhraseStatus.Foreground=saved?System.Windows.Media.Brushes.SeaGreen:System.Windows.Media.Brushes.Firebrick;
            PhraseStatus.Text=saved?"已保存。可随时修改，或点「恢复默认」。":"仅本次生效，请检查设置文件的写入权限。";
            if(listener!=null) Hint.Text=ListeningHint();
        }
        catch(Exception ex)
        {
            PhraseStatus.Foreground=System.Windows.Media.Brushes.Firebrick;
            PhraseStatus.Text="未更改。"+ex.Message;
        }
    }

    private string ListeningHint() => testing ? $"请说「{phrase}」。只测试识别，不打开 Skydive。" : $"正在等待「{phrase}」。最小化后仍会监听。";

    private bool Save()
    {
        try
        {
            File.WriteAllLines("settings.txt.new",new[]{Hotkey.Text,Sensitivity.SelectedIndex.ToString(),Mode.SelectedIndex==0?"direct":"keyboard",phrase});
            File.Move("settings.txt.new","settings.txt",true);
            return true;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {
            Hint.Text="设置仅本次生效，请检查目录写入权限。";
            return false;
        }
    }

    private static bool Valid(Key key,ModifierKeys mods) =>
        (mods & ModifierKeys.Windows)==0 && (mods & (ModifierKeys.Control|ModifierKeys.Alt))!=0 &&
        (key==Key.Space || key>=Key.A && key<=Key.Z || key>=Key.F1 && key<=Key.F12 || key>=Key.D0 && key<=Key.D9);

    private void RecordKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Tab) return;
        e.Handled=true;
        var k=e.Key==Key.System ? e.SystemKey : e.Key;
        if(k==Key.Back) Hotkey.Text=DefaultKey;
        else if(Valid(k,Keyboard.Modifiers)) Hotkey.Text=new KeyGestureConverter().ConvertToInvariantString(new KeyGesture(k,Keyboard.Modifiers))!;
        else return;
        Save();
        Go.Focus();
    }

    private void RefreshDevice()
    {
        try
        {
            using var devices=new MMDeviceEnumerator();
            using var mic=devices.GetDefaultAudioEndpoint(DataFlow.Capture,Role.Multimedia);
            Device.Text=(mic.AudioEndpointVolume.Mute?"已静音 · ":"")+mic.FriendlyName;
        }
        catch { Device.Text="请检查系统默认输入设备"; }
    }

    private void Toggle(bool test)
    {
        if(listener!=null) Stop();
        else Start(test);
    }

    private async Task Wake()
    {
        if(pending!=null || (listener!=null && testing)) return;
        using var request=pending=new CancellationTokenSource();
        string key=Hotkey.Text;
        bool direct=Mode.SelectedIndex==0;
        Launch.IsEnabled=Mode.IsEnabled=Try.IsEnabled=false;
        Go.IsEnabled=listener!=null;
        Hint.Text=direct?"直接唤起 Skydive，等待 Skydive 收音…":$"使用 {key} 唤醒，等待 Skydive 收音…";
        try
        {
            var result=await Task.Run(()=>Shortcut.Wake(key,direct,request.Token));
            if(request.IsCancellationRequested) return;
            Hint.Text=DateTime.Now.ToString("HH:mm:ss")+"  "+result.message;
            if(result.ok) SystemSounds.Asterisk.Play();
        }
        catch(OperationCanceledException) { }
        catch(Exception ex) { Hint.Text="无法确认收音。"+ex.Message; }
        finally
        {
            pending=null;
            Mode.IsEnabled=Launch.IsEnabled=Go.IsEnabled=true;
            Try.IsEnabled=listener==null;
        }
    }

    private void Start(bool test)
    {
        if(listener!=null) return;
        RefreshDevice();
        try
        {
            testing=test;
            var current=listener=new Listener(Sensitivity.SelectedIndex,phrase);
            current.Heard += ()=>Dispatcher.InvokeAsync(async ()=>{
                if(current!=listener) return;
                if(!test) { await Wake(); return; }
                Hint.Text=DateTime.Now.ToString("HH:mm:ss")+$"  听到了「{phrase}」，未唤起 Skydive。";
                SystemSounds.Asterisk.Play();
            });
            current.Failed += error=>Dispatcher.InvokeAsync(()=>{ if(current==listener) { Stop(); Hint.Text=error; Restore(); } });
            current.Start();
            meterTimer.Start();
            State.Text=test?"仅测试":"正在监听";
            tray.Text="嘿 Sky · "+State.Text+" · "+phrase;
            Options.IsEnabled=false;
            Launch.IsEnabled=Mode.IsEnabled=!test;
            Go.Content=test?"测试中":"暂停监听";
            Go.IsEnabled=!test;
            Try.Content=test?"结束测试":"只测试";
            Try.IsEnabled=test;
            toggle.Text=test?"结束测试":"暂停监听";
            Hint.Text=ListeningHint();
        }
        catch(Exception ex) { Stop(); Hint.Text="启动失败，请检查麦克风与模型文件。"+ex.Message; }
    }

    private void Stop()
    {
        pending?.Cancel();
        Launch.IsEnabled=Mode.IsEnabled=true;
        var old=listener;
        listener=null;
        old?.Dispose();
        meterTimer.Stop();
        Meter.Value=0;
        Go.Content=toggle.Text="开始监听";
        Try.Content="只测试";
        Go.IsEnabled=Try.IsEnabled=Options.IsEnabled=true;
        State.Text="已暂停";
        tray.Text="嘿 Sky · 已暂停";
        Hint.Text="本工具已停止收音。Skydive 需要单独停止。";
    }
}
