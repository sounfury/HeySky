// 唤起 Skydive，通过系统音频会话确认它是否已经开始收音。
using System;
using System.Diagnostics;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using System.Windows.Input;
using NAudio.CoreAudioApi;

internal static class Shortcut
{
    internal static async Task<(bool ok, string message)> Wake(string shortcut, bool direct, CancellationToken token)
    {
        int[] ids=Processes();
        if(ids.Length==0) return (false,"请先在 ChatGPT 中启动 Skydive。");
        if(Recording(ids)) return (false,"Skydive 已在收音，未重复唤醒。");
        KeyGesture? gesture=null;
        if(!direct)
        {
            gesture=(KeyGesture)new KeyGestureConverter().ConvertFromInvariantString(shortcut)!;
            if(!await WaitForKeys(gesture,token)) return (false,"快捷键被占用，请松开冲突的键后再说一次。");
            if(Recording(ids)) return (false,"Skydive 已在收音，未重复唤醒。");
        }
        bool expanded=Expanded(ids);
        token.ThrowIfCancellationRequested();
        string? error=await Activate(ids,gesture,expanded,token);
        if(error!=null) return (false,error);
        // 暂停后窗口仍展开，第一次操作会将它收起。仅在确认已收起且仍未收音时再打开一次。
        bool reopened=false;
        if(expanded)
        {
            var elapsed=Stopwatch.StartNew();
            int hiddenCount=0;
            const int minimumDelay=400;
            for(int i=0;i<35;i++)
            {
                await Task.Delay(70,token);
                if(Recording(ids)) return (true,"已确认 Skydive 正在使用麦克风。");
                hiddenCount=Expanded(ids) ? 0 : hiddenCount+1;
                if(hiddenCount<3 || elapsed.ElapsedMilliseconds<minimumDelay) continue;
                if(gesture!=null && !await WaitForKeys(gesture,token))
                    return (false,"已收起，快捷键正在使用。松开冲突键后再喊一次。");
                if(!Processes().Intersect(ids).Any()) return (false,"Skydive 已退出，请重新启动。");
                token.ThrowIfCancellationRequested();
                if(Expanded(ids) || Recording(ids)) break;
                error=await Activate(ids,gesture,false,token);
                if(error!=null) return (false,error);
                reopened=true;
                break;
            }
        }
        for(int i=0;i<28;i++)
        {
            await Task.Delay(i<4 ? 100 : 250,token);
            if(Recording(ids)) return (true,reopened ? "已从暂停状态重新打开，确认 Skydive 正在收音。" : "已确认 Skydive 正在使用麦克风。");
        }
        if(Expanded(ids)) return (false,"Skydive 已展开，尚未检测到收音。请检查语音状态。");
        return (false,direct ? "Skydive 没有开始收音，请检查应用是否就绪。" : $"快捷键 {shortcut} 未生效，请切换到「直接唤起」。");
    }

    internal static bool CanLocateWindow() => FindTarget(Processes())!=IntPtr.Zero;
    internal static int ReadState()
    {
        var ids=Processes();
        if(ids.Length==0) return 3;
        if(Recording(ids)) return 2;
        return Expanded(ids) ? 1 : 0;
    }

    // ===== 私有方法 =====
    private static async Task<string?> Activate(int[] ids,KeyGesture? gesture,bool expanded,CancellationToken token)
    {
        if(gesture!=null)
        {
            string? error=Press(gesture);
            if(error!=null) return error;
            // 快捷键被忽略时，仅在原窗口状态持续不变且未开始收音的情况下改用直接唤起。
            for(int i=0;i<12;i++)
            {
                await Task.Delay(100,token);
                if(Expanded(ids)!=expanded || Recording(ids)) return null;
            }
        }
        token.ThrowIfCancellationRequested();
        if(Expanded(ids)!=expanded || Recording(ids)) return null;
        return ToggleWindow(ids);
    }

    private static int[] Processes()
    {
        var processes=Process.GetProcessesByName("Skydive");
        int[] ids=processes.Select(p=>p.Id).ToArray();
        foreach(var p in processes) p.Dispose();
        return ids;
    }

    private static bool Expanded(int[] ids)
    {
        // 任务栏代理窗口在两种状态下都存在，单独检查属于 Skydive 的 WinUI 窗口。
        bool found=false;
        EnumWindows((handle,_)=>{
            if(!IsWindowVisible(handle) || IsIconic(handle)) return true;
            GetWindowThreadProcessId(handle,out int pid);
            if(!ids.Contains(pid)) return true;
            var cls=new System.Text.StringBuilder(128);
            GetClassName(handle,cls,cls.Capacity);
            if(cls.ToString()!="WinUIDesktopWin32WindowClass") return true;
            found=true;
            return false;
        },IntPtr.Zero);
        return found;
    }

    private static bool Recording(int[] ids)
    {
        using var devices=new MMDeviceEnumerator();
        foreach(var mic in devices.EnumerateAudioEndPoints(DataFlow.Capture,DeviceState.Active))
        using(mic)
        {
            try
            {
                var sessions=mic.AudioSessionManager.Sessions;
                for(int i=0;i<sessions.Count;i++)
                {
                    using var session=sessions[i];
                    if((int)session.State==1 && ids.Contains((int)session.GetProcessID)) return true;
                }
            }
            catch(COMException) { }
        }
        return false;
    }

    // Skydive 自己的代理窗口接收 Windows 还原命令。仅向对应进程发送，不触碰前台程序。
    private static IntPtr FindTarget(int[] ids)
    {
        var target=IntPtr.Zero;
        EnumWindows((window,_)=>{
            if(!IsIconic(window)) return true;
            GetWindowThreadProcessId(window,out int pid);
            if(!ids.Contains(pid)) return true;
            var name=new System.Text.StringBuilder(128);
            GetClassName(window,name,name.Capacity);
            if(!name.ToString().StartsWith("OpenAI.Skydive.Taskbar.",StringComparison.Ordinal)) return true;
            target=window;
            return false;
        },IntPtr.Zero);
        return target;
    }

    private static string? ToggleWindow(int[] ids)
    {
        const int WmSysCommand=0x0112, ScRestore=0xF120;
        var window=FindTarget(ids);
        if(window==IntPtr.Zero) return "未找到 Skydive 窗口，请从 ChatGPT 打开一次 Skydive。";
        GetWindowThreadProcessId(window,out int pid);
        if(!ids.Contains(pid)) return "Skydive 窗口已更换，请重试。";
        if(!PostMessage(window,WmSysCommand,(IntPtr)ScRestore,IntPtr.Zero))
            return $"Windows 未能向 Skydive 发送指令（{Marshal.GetLastWin32Error()}）。";
        return null;
    }

    private static bool Down(int key) => GetAsyncKeyState(key)<0;

    private static bool Conflicts(KeyGesture gesture)
    {
        // 鼠标和普通移动键可以一直按住。只等待会改变组合键含义的按键。
        return Down(0x5b) || Down(0x5c) || Down(KeyInterop.VirtualKeyFromKey(gesture.Key))
            || (Down(0x11) && !gesture.Modifiers.HasFlag(ModifierKeys.Control))
            || (Down(0x10) && !gesture.Modifiers.HasFlag(ModifierKeys.Shift))
            || (Down(0x12) && !gesture.Modifiers.HasFlag(ModifierKeys.Alt));
    }

    private static async Task<bool> WaitForKeys(KeyGesture gesture,CancellationToken token)
    {
        long deadline=Environment.TickCount64+2200;
        while(Conflicts(gesture))
        {
            if(Environment.TickCount64>=deadline) return false;
            await Task.Delay(35,token);
        }
        return true;
    }

    private static string? Press(KeyGesture gesture)
    {
        if(Conflicts(gesture)) return "快捷键正在使用，请松开冲突键后重试。";
        // Ctrl、Shift、Alt 可使用任一侧已按住的键。仅释放本次补按的键。
        var keys=new List<int>(4);
        if(gesture.Modifiers.HasFlag(ModifierKeys.Control) && !Down(0x11)) keys.Add(0xA2);
        if(gesture.Modifiers.HasFlag(ModifierKeys.Shift) && !Down(0x10)) keys.Add(0xA0);
        if(gesture.Modifiers.HasFlag(ModifierKeys.Alt) && !Down(0x12)) keys.Add(0xA4);
        keys.Add(KeyInterop.VirtualKeyFromKey(gesture.Key));
        var inputs=keys.Select(k=>new Input{Type=1,Scan=(ushort)MapVirtualKey((uint)k,0),KeyFlags=8}).ToArray();
        if(inputs.Any(i=>i.Scan==0)) return "无法映射快捷键，请更换按键。";
        int count=(int)SendInput((uint)inputs.Length,inputs,40);
        bool released=true;
        try
        {
            if(count!=inputs.Length) return "Windows 未完整发送快捷键，请检查前台程序权限。";
            Thread.Sleep(45);
        }
        finally
        {
            for(int i=count-1;i>=0;i--)
            {
                var up=new[]{new Input{Type=1,Scan=inputs[i].Scan,KeyFlags=10}};
                if(SendInput(1,up,40)!=1 && SendInput(1,up,40)!=1) released=false;
            }
        }
        return released ? null : "系统未完整释放按键，请按下再松开该组合键。";
    }

    [StructLayout(LayoutKind.Explicit,Size=40)]
    private struct Input
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(10)] internal ushort Scan;
        [FieldOffset(12)] internal uint KeyFlags;
    }
    [DllImport("user32.dll",SetLastError=true)] private static extern bool PostMessage(IntPtr hwnd,int msg,IntPtr wp,IntPtr lp);
    private delegate bool WindowVisitor(IntPtr hwnd,IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor callback,IntPtr arg);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr hwnd,out int pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd,System.Text.StringBuilder name,int length);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count,Input[] inputs,int size);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint vk,uint type);
}
