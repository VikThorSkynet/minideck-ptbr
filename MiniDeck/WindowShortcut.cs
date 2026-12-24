using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

namespace MiniDeck;

internal static class WindowShortcut
{
    internal static string ProcessName(string value)
    {
        var name=value.Trim();
        if(name.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))name=name[..^4];
        if(string.IsNullOrWhiteSpace(name)||name.Length>100||name is "." or ".."||name.IndexOfAny(Path.GetInvalidFileNameChars())>=0)
            throw new InvalidDataException("Use o nome do executável de destino, por exemplo ChatGPT.exe.");
        return name;
    }

    private static readonly SemaphoreSlim activationQueue=new(1,1);

    internal static async Task Send(Window owner,string process,string shortcut,CancellationToken token)
    {
        await activationQueue.WaitAsync(token);
        try { await SendToWindow(owner,process,shortcut,token); }
        finally { activationQueue.Release(); }
    }

    private static async Task SendToWindow(Window owner,string process,string shortcut,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string name=ProcessName(process);
        IntPtr target=FindWindow(name);
        if(target==IntPtr.Zero)throw new InvalidOperationException("Abra "+name+" para usar este atalho.");
        IntPtr previous=GetForegroundWindow();
        if(previous!=target||IsIconic(target)) {
            if(IsHungAppWindow(target))throw new InvalidOperationException(name+" não está respondendo.");
            if(IsIconic(target))ShowWindowAsync(target,9); // SW_RESTORE

            if(!SetForegroundWindow(target)&&GetForegroundWindow()==previous) {
                var handle=new WindowInteropHelper(owner).EnsureHandle();
                var source=HwndSource.FromHwnd(handle);
                if(source!=null)await RunAsGlobalHotkey(source,()=>{
                    if(GetForegroundWindow()==previous)SetForegroundWindow(target);
                },token);
            }

            var timer=Stopwatch.StartNew();
            while(timer.ElapsedMilliseconds<350) {
                var active=GetForegroundWindow();
                if(active==target&&!IsIconic(target))break;
                if(active!=previous&&active!=target&&active!=IntPtr.Zero)break;
                await Task.Delay(15,token);
            }
        }

        token.ThrowIfCancellationRequested();
        if(GetForegroundWindow()!=target||IsIconic(target))
            throw new InvalidOperationException("O Windows não colocou "+name+" em foco. O atalho não foi enviado.");
        await InputSender.ShortcutAsync(shortcut,token);
    }

    private static IntPtr FindWindow(string name)
    {
        var ids=new HashSet<uint>();
        foreach(var process in Process.GetProcessesByName(name))using(process)ids.Add((uint)process.Id);
        if(ids.Count==0)return IntPtr.Zero;

        IntPtr target=IntPtr.Zero;
        EnumWindows((window,_)=>{
            GetWindowThreadProcessId(window,out uint pid);
            if(!ids.Contains(pid)||!IsWindowVisible(window)||GetWindowTextLength(window)==0)return true;
            int style=GetWindowLong(window,-20); // GWL_EXSTYLE
            const int toolWindow=0x80,appWindow=0x40000,noActivate=0x08000000;
            if((style&(toolWindow|noActivate))!=0||((style&appWindow)==0&&GetWindow(window,4)!=IntPtr.Zero))return true;
            if(DwmGetWindowAttribute(window,14,out int cloaked,sizeof(int))==0&&cloaked!=0)return true;
            target=window;
            return false;
        },IntPtr.Zero);
        return target;
    }

    internal static async Task RunAsGlobalHotkey(HwndSource source,Action activate,CancellationToken token)
    {
        const int id=0x4D44,wmHotkey=0x0312;
        const uint noRepeat=0x4000;
        IntPtr handle=source.Handle;
        // These legacy keys are separate from the F13–F24 used by the MiniDeck's layers.
        ushort key=0xF9; // VK_EREOF
        if(!RegisterHotKey(handle,id,noRepeat,key)) {
            key=0xF6; // VK_ATTN
            if(!RegisterHotKey(handle,id,noRepeat,key))return;
        }

        var received=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.AddHook(OnHotkey);
        try {
            token.ThrowIfCancellationRequested();
            InputSender.KeyTransitions(new[]{(key,false),(key,true)});
            try { await received.Task.WaitAsync(TimeSpan.FromMilliseconds(250),token); }
            catch(TimeoutException) { }
        }finally{
            if(!source.IsDisposed)source.RemoveHook(OnHotkey);
            UnregisterHotKey(handle,id);
        }

        IntPtr OnHotkey(IntPtr window,int message,IntPtr wParam,IntPtr lParam,ref bool handled)
        {
            if(message==wmHotkey&&wParam.ToInt64()==id&&(ushort)(lParam.ToInt64()>>16)==key) {
                handled=true;
                // Windows grants foreground activation while processing the registered hotkey.
                if(!token.IsCancellationRequested&&!received.Task.IsCompleted)activate();
                received.TrySetResult();
            }
            return IntPtr.Zero;
        }
    }

    private delegate bool EnumWindowsProc(IntPtr window,IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback,IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window,int command);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window,out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window,uint command);
    [DllImport("user32.dll",EntryPoint="GetWindowLongW")] private static extern int GetWindowLong(IntPtr window,int index);
    [DllImport("user32.dll",EntryPoint="GetWindowTextLengthW")] private static extern int GetWindowTextLength(IntPtr window);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window,uint attribute,out int value,int size);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool RegisterHotKey(IntPtr window,int id,uint modifiers,uint virtualKey);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool UnregisterHotKey(IntPtr window,int id);
}
