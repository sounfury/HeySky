// 唤起 Skydive，通过系统音频会话确认它是否已经开始收音。
using System;
using System.Diagnostics;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Input;
using NAudio.CoreAudioApi;

internal static class Shortcut
{
    internal static async Task<(bool ok, string message)> Wake(string shortcut, bool taskbar, CancellationToken token)
    {
        int[] ids=Processes();
        if(ids.Length==0) return (false,"请先在 ChatGPT 中启动 Skydive。");
        if(Recording(ids)) return (false,"Skydive 已在收音，未重复唤醒。");
        bool expanded=Expanded(ids);
        token.ThrowIfCancellationRequested();
        string? error=taskbar ? ClickTaskbar(token) : Press(shortcut);
        if(error!=null) return (false,error);
        // 暂停后窗口仍展开，第一次操作会将它收起。仅在确认已收起且仍未收音时再打开一次。
        bool reopened=false;
        if(expanded)
        {
            var elapsed=Stopwatch.StartNew();
            int hiddenCount=0;
            int minimumDelay=taskbar ? (int)GetDoubleClickTime()+60 : 220;
            for(int i=0;i<35;i++)
            {
                await Task.Delay(70,token);
                if(Recording(ids)) return (true,"已确认 Skydive 正在使用麦克风。");
                hiddenCount=Expanded(ids) ? 0 : hiddenCount+1;
                if(hiddenCount<3 || elapsed.ElapsedMilliseconds<minimumDelay) continue;
                if(!Processes().Intersect(ids).Any()) return (false,"Skydive 已退出，请重新启动。");
                token.ThrowIfCancellationRequested();
                if(Expanded(ids) || Recording(ids)) break;
                error=taskbar ? ClickTaskbar(token) : Press(shortcut);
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
        return (false,taskbar ? "未检测到 Skydive 收音。请切到「模拟按键」再试。" : "未检测到 Skydive 收音。请切到「任务栏图标」再试。");
    }

    internal static bool CanLocateButton() => Locate(out _);
    internal static int ReadState()
    {
        var ids=Processes();
        if(ids.Length==0) return 3;
        if(Recording(ids)) return 2;
        return Expanded(ids) ? 1 : 0;
    }

    // ===== 私有方法 =====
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

    private static bool Locate(out Point target)
    {
        target=default;
        var hwnd=FindWindow("Shell_TrayWnd",null);
        if(hwnd==IntPtr.Zero) return false;
        var bar=AutomationElement.FromHandle(hwnd);
        var condition=new PropertyCondition(AutomationElement.ClassNameProperty,"Taskbar.TaskListButtonAutomationPeer");
        AutomationElement? match=null;
        foreach(AutomationElement item in bar.FindAll(TreeScope.Descendants,condition))
        {
            var info=item.Current;
            if(!info.AutomationId.StartsWith("Appid: OpenAI.Skydive.",StringComparison.OrdinalIgnoreCase) || !info.IsEnabled || info.IsOffscreen) continue;
            if(match!=null) return false;
            match=item;
        }
        if(match==null) return false;
        var rect=match.Current.BoundingRectangle;
        if(rect.IsEmpty || rect.Width<6 || rect.Height<6) return false;
        target=new Point{X=(int)(rect.Left+rect.Width/2),Y=(int)(rect.Top+rect.Height/2)};
        return GetAncestor(WindowFromPhysicalPoint(target),2)==hwnd;
    }

    private static bool Busy() => new[]{1,2,4,0x10,0x11,0x12,0x5b,0x5c}.Any(k=>GetAsyncKeyState(k)<0);

    private static string? ClickTaskbar(CancellationToken token)
    {
        var context=SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            if(!Locate(out Point dest)) return "无法定位 Skydive 任务栏图标，请切换到模拟按键。";
            if(!GetPhysicalCursorPos(out var origin) || Busy()) return "请松开鼠标和修饰键后再试。";
            int x=GetSystemMetrics(76), y=GetSystemMetrics(77), w=GetSystemMetrics(78), h=GetSystemMetrics(79);
            Input Move(Point pt) => new Input{X=(int)((pt.X-x+0.5)*65536/w),Y=(int)((pt.Y-y+0.5)*65536/h),MouseFlags=0xc001};
            // 同一批输入里恢复指针位置，目标仍属于系统任务栏时才提交。
            var batch=new[]{Move(dest),new Input{MouseFlags=2},new Input{MouseFlags=4},Move(origin)};
            token.ThrowIfCancellationRequested();
            if(GetAncestor(WindowFromPhysicalPoint(dest),2)!=FindWindow("Shell_TrayWnd",null)) return "任务栏被遮挡，已取消本次唤醒。";
            return SendInput(4,batch,40)==4 ? null : "Windows 未能点击图标，请改用模拟按键。";
        }
        finally { if(context!=IntPtr.Zero) SetThreadDpiAwarenessContext(context); }
    }

    private static string? Press(string shortcut)
    {
        var gesture=(KeyGesture)new KeyGestureConverter().ConvertFromInvariantString(shortcut)!;
        var keys=new List<int>();
        if(gesture.Modifiers.HasFlag(ModifierKeys.Control)) keys.Add(0xA2);
        if(gesture.Modifiers.HasFlag(ModifierKeys.Shift)) keys.Add(0xA0);
        if(gesture.Modifiers.HasFlag(ModifierKeys.Alt)) keys.Add(0xA4);
        keys.Add(KeyInterop.VirtualKeyFromKey(gesture.Key));
        if(Busy() || GetAsyncKeyState(keys.Last())<0) return "请松开按键后再试。";
        var down=new Stack<ushort>();
        try
        {
            foreach(int key in keys)
            {
                ushort scan=(ushort)MapVirtualKey((uint)key,0);
                if(scan==0 || SendInput(1,new[]{new Input{Type=1,Scan=scan,KeyFlags=8}},40)!=1) return "按键被系统拒绝，请改用任务栏图标。";
                down.Push(scan);
                Thread.Sleep(key==keys.Last()?100:30);
            }
        }
        finally
        {
            while(down.TryPop(out var scan)) SendInput(1,new[]{new Input{Type=1,Scan=scan,KeyFlags=10}},40);
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X,Y; }
    [StructLayout(LayoutKind.Explicit,Size=40)]
    private struct Input
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(8)] internal int X;
        [FieldOffset(12)] internal int Y;
        [FieldOffset(20)] internal uint MouseFlags;
        [FieldOffset(10)] internal ushort Scan;
        [FieldOffset(12)] internal uint KeyFlags;
    }
    private delegate bool WindowVisitor(IntPtr hwnd,IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor callback,IntPtr arg);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr hwnd,out int pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd,System.Text.StringBuilder name,int length);
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count,Input[] inputs,int size);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint vk,uint type);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern IntPtr FindWindow(string className,string? title);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd,uint flag);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPhysicalPoint(Point point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int id);
    [DllImport("user32.dll")] private static extern bool GetPhysicalCursorPos(out Point pt);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
}
