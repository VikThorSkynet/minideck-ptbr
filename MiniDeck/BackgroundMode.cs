using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace MiniDeck;

// Windows 11 slows down programs without a visible window. The deck must answer while a game has the focus.
internal static class BackgroundMode
{
    public static void Apply()
    {
        try {
            using var process=Process.GetCurrentProcess();
            process.PriorityClass=ProcessPriorityClass.AboveNormal;
            // Execution speed and timer resolution: controlled here (ControlMask) and never throttled (StateMask=0).
            var state=new PowerThrottling{Version=1,ControlMask=1|4,StateMask=0};
            SetProcessInformation(process.Handle,4,ref state,Marshal.SizeOf<PowerThrottling>());
        }catch(Exception e)when(e is Win32Exception or InvalidOperationException or EntryPointNotFoundException){}
    }
    [StructLayout(LayoutKind.Sequential)]private struct PowerThrottling{public uint Version,ControlMask,StateMask;}
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool SetProcessInformation(IntPtr process,int kind,ref PowerThrottling state,int size);
}

// Records only presses that the hook missed, to tell which program was in front.
internal static class InputLog
{
    public const string FileName="entrada.log";
    private const long MaximumBytes=100_000;
    public static void Missed(string folder,DeckConfig config,DeckLayer layer,int vk)
    {
        try {
            string path=Path.Combine(folder,FileName);
            if(File.Exists(path)&&new FileInfo(path).Length>MaximumBytes)File.Delete(path);
            File.AppendAllText(path,$"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} F{vk-0x6F} chegou só pela leitura USB · camada {layer.Name} · em foco: {Foreground()}{Environment.NewLine}");
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
    }
    private static string Foreground()
    {
        GetWindowThreadProcessId(GetForegroundWindow(),out uint id);
        try{using var process=Process.GetProcessById((int)id);return process.ProcessName;}
        catch(Exception e)when(e is ArgumentException or InvalidOperationException){return "desconhecido";}
    }
    [DllImport("user32.dll")]private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]private static extern uint GetWindowThreadProcessId(IntPtr window,out uint process);
}
