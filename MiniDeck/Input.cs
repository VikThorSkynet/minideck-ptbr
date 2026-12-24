using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;

namespace MiniDeck;

public sealed class RawKeyboard : IDisposable
{
    private readonly HwndSource source;
    private readonly Dictionary<IntPtr,bool> miniDevices=new();
    private readonly HashSet<(IntPtr,int)> held=new();
    public event Action<int,bool,uint>? Key;
    public event Action? MiniDeviceChanged;
    public RawKeyboard(IntPtr hwnd)
    {
        source=HwndSource.FromHwnd(hwnd)??throw new InvalidOperationException("Janela indisponível.");
        var devices=new[]{new RawDevice { UsagePage=1, Usage=6, Flags=0x100|0x2000, Target=hwnd }};
        if(!RegisterRawInputDevices(devices,1,(uint)Marshal.SizeOf<RawDevice>())) throw new Win32Exception();
        source.AddHook(Hook);
        uint count=0,size=(uint)Marshal.SizeOf<DeviceEntry>();
        if(GetRawInputDeviceList(null,ref count,size)==0&&count>0) {
            var current=new DeviceEntry[count];
            uint read=GetRawInputDeviceList(current,ref count,size);
            if(read!=uint.MaxValue)for(int i=0;i<read;i++)if(current[i].Type==1)Identify(current[i].Handle);
        }
    }
    private IntPtr Hook(IntPtr hwnd,int msg,IntPtr wParam,IntPtr lParam,ref bool handled)
    {
        if(msg==0xFE) {
            bool changed=wParam.ToInt64()==1?Identify(lParam)==true:!miniDevices.Remove(lParam,out bool mini)||mini;
            if(changed)MiniDeviceChanged?.Invoke();
            return IntPtr.Zero;
        }
        if(msg!=0xFF) return IntPtr.Zero;
        uint size=(uint)Marshal.SizeOf<Packet>(),headerSize=(uint)Marshal.SizeOf<Header>();
        uint read=GetRawInputData(lParam,0x10000003,out var packet,ref size,headerSize);
        if(read<headerSize+Marshal.SizeOf<Keyboard>()||read>Marshal.SizeOf<Packet>())return IntPtr.Zero;
        if(packet.Header.Type!=1||packet.Header.Device==IntPtr.Zero||packet.Keyboard.VKey is <0x7C or >0x87)return IntPtr.Zero;
        if(Identify(packet.Header.Device)!=true)return IntPtr.Zero;
        bool down=(packet.Keyboard.Flags&1)==0;
        var key=(packet.Header.Device,(int)packet.Keyboard.VKey);
        if(down&&!held.Add(key))return IntPtr.Zero;
        if(!down)held.Remove(key);
        Key?.Invoke(key.Item2,down,unchecked((uint)GetMessageTime()));
        // DefWindowProc must still process foreground WM_INPUT cleanup.
        return IntPtr.Zero;
    }
    private bool? Identify(IntPtr device)
    {
        if(miniDevices.TryGetValue(device,out bool mini))return mini;
        uint count=0;
        if(GetRawInputDeviceInfo(device,0x20000007,null,ref count)!=0||count==0)return null;
        var name=new StringBuilder((int)count+1);
        if(GetRawInputDeviceInfo(device,0x20000007,name,ref count)==uint.MaxValue)return null;
        return miniDevices[device]=IsMini(name.ToString());
    }
    public void ResetPressedKeys()=>held.Clear();
    public static bool IsMini(string name) => name.Contains("VID_1189&PID_8890",StringComparison.OrdinalIgnoreCase);
    public void Dispose()
    {
        source.RemoveHook(Hook);
        RegisterRawInputDevices(new[]{new RawDevice{UsagePage=1,Usage=6,Flags=1,Target=IntPtr.Zero}},1,(uint)Marshal.SizeOf<RawDevice>());
    }
    [StructLayout(LayoutKind.Sequential)] private struct RawDevice { public ushort UsagePage,Usage; public uint Flags; public IntPtr Target; }
    [StructLayout(LayoutKind.Sequential)] private struct Header { public uint Type,Size; public IntPtr Device,WParam; }
    [StructLayout(LayoutKind.Sequential)] private struct Keyboard { public ushort MakeCode,Flags,Reserved,VKey; public uint Message,Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Packet { public Header Header; public Keyboard Keyboard; public ulong UnionPadding; }
    [StructLayout(LayoutKind.Sequential)] private struct DeviceEntry { public IntPtr Handle; public uint Type; }
    [DllImport("user32.dll",SetLastError=true)] private static extern bool RegisterRawInputDevices(RawDevice[] devices,uint count,uint size);
    [DllImport("user32.dll")] private static extern int GetMessageTime();
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr raw,uint cmd,out Packet data,ref uint size,uint header);
    [DllImport("user32.dll")] private static extern uint GetRawInputDeviceList([Out] DeviceEntry[]? devices,ref uint count,uint size);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern uint GetRawInputDeviceInfo(IntPtr device,uint cmd,StringBuilder? data,ref uint size);
}

public sealed class LayerEngine
{
    public DeckConfig Config { get; private set; }
    private readonly List<(int Slot,string Layer)> holds=new();
    public event Action? Changed;
    public LayerEngine(DeckConfig c) { Config=c; }
    public DeckLayer Current => Config.Layers.First(l=>l.Id==(holds.Count>0?holds[^1].Layer:Config.ActiveLayer));
    public void Replace(DeckConfig c) { holds.Clear(); Config=c; Changed?.Invoke(); }
    public void Select(string id) { if(!Config.Layers.Any(l=>l.Id==id)) throw new InvalidOperationException("Camada não encontrada."); Config.ActiveLayer=id; Changed?.Invoke(); }
    public DeckAction? Handle(int slot,bool down)
    {
        if(!down) { if(holds.RemoveAll(h=>h.Slot==slot)>0) Changed?.Invoke(); return null; }
        if(!Current.Actions.TryGetValue(slot,out var a)) return null;
        if(a.Kind=="holdLayer") { if(Config.Layers.Any(l=>l.Id==a.Target)) { holds.Add((slot,a.Target)); Changed?.Invoke(); } return null; }
        if(a.Kind=="nextLayer"||a.Kind=="previousLayer") {
            int i=Config.Layers.IndexOf(Current), count=Config.Layers.Count;
            Select(Config.Layers[(i+(a.Kind=="nextLayer"?1:count-1))%count].Id); return null;
        }
        if(a.Kind=="layer") { Select(a.Target); return null; }
        return a;
    }
    public void ReleaseAll() { if(holds.Count==0) return; holds.Clear(); Changed?.Invoke(); }
}

public static class InputSender
{
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public KeyInput Key; [FieldOffset(0)] public MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyInput { public ushort Vk,Scan; public uint Flags,Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X,Y; public uint Data,Flags,Time; public UIntPtr Extra; }
    [DllImport("user32.dll",SetLastError=true)] private static extern uint SendInput(uint count,Input[] inputs,int size);
    private static void Send(IEnumerable<Input> sequence) { var inputs=sequence.ToArray(); if(SendInput((uint)inputs.Length,inputs,Marshal.SizeOf<Input>())!=inputs.Length) throw new InvalidOperationException("O Windows bloqueou a ação. Aplicativos executados como administrador podem exigir o mesmo nível de acesso."); }
    public static ushort Vk(string name)
    {
        name=name.Trim().ToUpperInvariant();
        if(name.Length==1&&char.IsAsciiLetterOrDigit(name[0])) return name[0];
        if(name.StartsWith("F")&&int.TryParse(name[1..],out int f)&&f>=1&&f<=24) return (ushort)(0x6F+f);
        if(name.StartsWith("NUM")&&name.Length==4&&char.IsAsciiDigit(name[3]))return (ushort)(0x60+name[3]-'0');
        return name switch { "CTRL" or "CONTROL"=>0x11,"SHIFT"=>0x10,"ALT"=>0x12,"WIN"=>0x5B,"RCTRL"=>0xA3,"RALT"=>0xA5,"RSHIFT"=>0xA1,"RWIN"=>0x5C,"ENTER"=>0x0D,"TAB"=>9,"ESC" or "ESCAPE"=>0x1B,"SPACE" or "ESPAÇO"=>0x20,"BACKSPACE"=>8,"DELETE" or "DEL"=>0x2E,"INSERT"=>0x2D,"HOME"=>0x24,"END"=>0x23,"PAGEUP"=>0x21,"PAGEDOWN"=>0x22,"LEFT"=>0x25,"UP"=>0x26,"RIGHT"=>0x27,"DOWN"=>0x28,_=>Enum.TryParse<System.Windows.Forms.Keys>(name,true,out var key)&&Enum.IsDefined(typeof(System.Windows.Forms.Keys),key)&&(int)key>0&&(int)key<256?(ushort)key:throw new FormatException("Tecla não reconhecida: "+name) };
    }
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code,uint type);
    // Chromium/Electron apps (e.g. Claude) derive KeyboardEvent.code from the scan code; without it shortcuts arrive with an empty code.
    public static ushort ScanCode(ushort vk) => (ushort)MapVirtualKey(vk,0);
    private static Input K(ushort vk,bool up=false) => new(){Type=1,Data=new(){Key=new(){Vk=vk,Scan=ScanCode(vk),Flags=(up?2u:0u)|(vk is >=0x21 and <=0x2E or 0x5B or 0x5C or 0xA3 or 0xA5?1u:0u)}}};
    public static void KeyTransitions(IReadOnlyList<(ushort Key,bool Up)> keys){if(keys.Count>0)Send(keys.Select(k=>K(k.Key,k.Up)));}
    // OBS and many games read the key state every 25 ms instead of receiving messages.
    // A press must last at least two of those readings to be noticed.
    public const int MinimumHoldMs=60;
    private static readonly SemaphoreSlim shortcutQueue=new(1,1);
    public static async Task ShortcutAsync(string text,CancellationToken token)
    {
        var keys=text.Split('+',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries).Select(Vk).ToArray();
        if(keys.Length==0)throw new FormatException("Informe um atalho, como Ctrl+Shift+M.");
        await shortcutQueue.WaitAsync(token);
        try {
            try { Send(keys.Select(v=>K(v)));await Task.Delay(MinimumHoldMs,CancellationToken.None); }
            finally { Send(keys.Reverse().Select(v=>K(v,true))); }
        }finally{shortcutQueue.Release();}
    }
    public static void Media(string type) { ushort vk=type switch {"play"=>0xB3,"next"=>0xB0,"previous"=>0xB1,"stop"=>0xB2,"mute"=>0xAD,"up"=>0xAF,"down"=>0xAE,_=>throw new FormatException("Ação de mídia inválida.")}; Send(new[]{K(vk),K(vk,true)}); }
    public static void Text(string text)
    {
        // UTF-16 pairs are passed through as consecutive Unicode input events.
        Send(text.SelectMany(c=>new[]{new Input{Type=1,Data=new(){Key=new(){Scan=c,Flags=4}}},new Input{Type=1,Data=new(){Key=new(){Scan=c,Flags=6}}}}));
    }
    public static void Mouse(string type)
    {
        string? modifier=type.StartsWith("ctrl")?"Ctrl":type.StartsWith("shift")?"Shift":type.StartsWith("alt")?"Alt":null;
        if(modifier!=null) {
            bool up=type.EndsWith("Up",StringComparison.Ordinal);
            var mouse=new Input{Type=0,Data=new(){Mouse=new(){Flags=0x800,Data=up?120u:unchecked((uint)-120)}}};
            Send(new[]{K(Vk(modifier)),mouse,K(Vk(modifier),true)});return;
        }
        uint a=type switch {"left"=>2,"right"=>8,"middle"=>0x20,"up" or "down"=>0x800,_=>throw new FormatException("Ação de mouse inválida.")};
        var first=new Input{Type=0,Data=new(){Mouse=new(){Flags=a,Data=type=="down"?unchecked((uint)-120):type=="up"?120u:0}}};
        if(type=="up"||type=="down") Send(new[]{first}); else Send(new[]{first,new Input{Type=0,Data=new(){Mouse=new(){Flags=a*2}}}});
    }
}
