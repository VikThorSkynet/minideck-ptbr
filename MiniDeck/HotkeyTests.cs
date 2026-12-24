using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace MiniDeck;
public static class HotkeyTests
{
    public static int NativeSmoke(string path)
    {
        try {
            var hook=new ReservedFunctionHook();bool started=hook.Running;hook.Configure(true,0);bool enabled=hook.Active;hook.Configure(false,0);bool disabled=!hook.Active;hook.Dispose();
            Check(started&&enabled&&disabled&&!hook.Running);
            RecoversFromGameHook();
            System.IO.File.WriteAllText(path,JsonSerializer.Serialize(new{Passed=2,Failed=0,Note="Hook nativo iniciou, alternou o estado e encerrou a thread. Também voltou a receber teclas depois que outro hook, instalado na frente, deixou de repassá-las. Só F24 simulado, retido pelo próprio teste; sem escrita USB."},Catalog.Json));return 0;
        }catch(Exception e){System.IO.File.WriteAllText(path,JsonSerializer.Serialize(new{Passed=0,Failed=1,Error=e.ToString()},Catalog.Json));return 1;}
    }
    // Reproduces a game that starts after the MiniDeck and does not pass the keys on.
    private static void RecoversFromGameHook()
    {
        using var deck=new ReservedFunctionHook();deck.Configure(true,0);
        WaitUntil(()=>deck.Installs>=2); // Turning the layers on also moves the hook to the front.
        using var game=new BlockingHook();
        int before=deck.Observed;
        void Tap(){int seen=game.Seen;InputSender.KeyTransitions(new[]{((ushort)0x87,false),((ushort)0x87,true)});WaitUntil(()=>game.Seen>=seen+2);}
        Tap();Check(deck.Observed==before);
        int installs=deck.Installs;deck.Reinstall();WaitUntil(()=>deck.Installs>installs);
        Tap();Check(deck.Observed==before+2);
    }
    private static void WaitUntil(Func<bool> condition){if(!System.Threading.SpinWait.SpinUntil(condition,3000))throw new TimeoutException("O hook de teste não respondeu a tempo.");}
    private sealed class BlockingHook : IDisposable
    {
        private delegate IntPtr Proc(int code,IntPtr message,IntPtr data);
        private readonly Proc proc;private readonly System.Threading.Thread thread;private readonly System.Threading.ManualResetEventSlim ready=new();
        private uint id;private IntPtr hook;private int seen;
        public int Seen=>System.Threading.Volatile.Read(ref seen);
        public BlockingHook()
        {
            proc=(code,message,data)=>{
                if(code>=0&&System.Runtime.InteropServices.Marshal.ReadInt32(data)==0x87){System.Threading.Interlocked.Increment(ref seen);return new IntPtr(1);}
                return CallNextHookEx(hook,code,message,data);
            };
            thread=new System.Threading.Thread(()=>{
                id=GetCurrentThreadId();hook=SetWindowsHookEx(13,proc,GetModuleHandle(null),0);ready.Set();
                System.Windows.Threading.Dispatcher.Run();
                UnhookWindowsHookEx(hook);
            }){IsBackground=true};thread.Start();ready.Wait(3000);Check(hook!=IntPtr.Zero);
        }
        public void Dispose(){System.Windows.Threading.Dispatcher.FromThread(thread)?.InvokeShutdown();thread.Join(1500);}
        [System.Runtime.InteropServices.DllImport("user32.dll",EntryPoint="SetWindowsHookExW")]private static extern IntPtr SetWindowsHookEx(int kind,Proc proc,IntPtr module,uint thread);
        [System.Runtime.InteropServices.DllImport("user32.dll")]private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [System.Runtime.InteropServices.DllImport("user32.dll")]private static extern IntPtr CallNextHookEx(IntPtr hook,int code,IntPtr message,IntPtr data);
        [System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode)]private static extern IntPtr GetModuleHandle(string? name);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]private static extern uint GetCurrentThreadId();
    }
    private static void Check(bool value){if(!value)throw new Exception("Falha no isolamento dos atalhos por camada.");}
    public static void Register(Action<string,Action> test)
    {
        test("Atalhos: primeira camada Ctrl+F13–F18, segunda Ctrl+F19–F24, terceira Alt+F13–F18",()=>{
            var c=DeckConfig.Create();
            Check(string.Join(",",Enumerable.Range(1,6).Select(s=>LayerHotkeys.Get(c,c.Layers[0],s)!.Label))=="Ctrl+F13,Ctrl+F14,Ctrl+F15,Ctrl+F16,Ctrl+F17,Ctrl+F18");
            Check(string.Join(",",Enumerable.Range(1,6).Select(s=>LayerHotkeys.Get(c,c.Layers[1],s)!.Label))=="Ctrl+F19,Ctrl+F20,Ctrl+F21,Ctrl+F22,Ctrl+F23,Ctrl+F24");
            Check(LayerHotkeys.Get(c,c.Layers[2],5)!.Label=="Alt+F17"&&LayerHotkeys.Get(c,c.Layers[2],6)!.Label=="Alt+F18");
        });
        test("Atalhos: nenhuma camada usa um F puro, que é o que o teclado emite se um jogo impedir o isolamento",()=>{
            for(int keys=1;keys<=12;keys++) {
                var c=DeckConfig.Create();c.KeyCount=keys;for(int i=c.Layers.Count;i<100;i++)c.Layers.Add(new());LayerHotkeys.EnsureBanks(c);
                var all=c.Layers.SelectMany(l=>Enumerable.Range(1,keys).Select(s=>LayerHotkeys.Get(c,l,s))).Where(h=>h!=null).ToArray();
                Check(all.Length>0&&all.All(h=>h!.Modifiers!=0)&&all.Select(h=>h!.Label).Distinct().Count()==all.Length);
            }
        });
        test("Atalhos: perfil com F14 na camada OBS muda só essa camada, avisa e guarda o perfil anterior",()=>{
            var c=DeckConfig.Create();c.NextHotkeyBank=5;c.Layers[0].HotkeyBank=0;c.Layers[1].HotkeyBank=4;c.Layers[2].HotkeyBank=2;
            c.Layers[0].Name="OBS";c.Layers[0].Actions[2]=new(){Name="Iniciar Gravação"};c.ActiveLayer=c.Layers[0].Id;
            var folder=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"MiniDeck-test-"+Guid.NewGuid().ToString("N"));System.IO.Directory.CreateDirectory(folder);
            try {
                var store=new ProfileStore(folder);System.IO.File.WriteAllText(store.FilePath,JsonSerializer.Serialize(c,Catalog.Json));
                var loaded=store.Load();
                Check(LayerHotkeys.Get(loaded,loaded.Layers[0],2)!.Label=="Alt+F20"&&loaded.Layers[1].HotkeyBank==4&&loaded.Layers[2].HotkeyBank==2);
                Check(LayerHotkeys.MovedNotice(loaded)!.EndsWith("OBS: Alt+F20",StringComparison.Ordinal));
                Check(System.IO.File.ReadAllText(System.IO.Path.Combine(folder,"perfil-antes-dos-novos-atalhos.json")).Contains("\"HotkeyBank\": 0",StringComparison.Ordinal));
                store.Save(loaded);Check(LayerHotkeys.MovedNotice(store.Load())==null);
            }finally{System.IO.Directory.Delete(folder,true);}
        });
        test("Atalhos: 84 combinações exclusivas sem F25 nem reutilização ao exceder o limite",()=>{
            var c=DeckConfig.Create();for(int i=c.Layers.Count;i<100;i++)c.Layers.Add(new());
            var all=c.Layers.SelectMany(l=>Enumerable.Range(1,6).Select(s=>LayerHotkeys.Get(c,l,s))).Where(h=>h!=null).ToArray();
            Check(all.Length==LayerHotkeys.Available&&all.Select(h=>h!.Label).Distinct().Count()==84&&all.All(h=>h!.Function>=13&&h.Function<=24));
            Check(LayerHotkeys.Get(c,c.Layers[14],1)==null&&LayerHotkeys.Get(c,c.Layers[0],13)==null);
        });
        test("Atalhos: excluir ou reordenar camadas não troca seus bancos",()=>{
            var c=DeckConfig.Create();LayerHotkeys.EnsureBanks(c);var audio=c.Layers[1];string before=LayerHotkeys.Get(c,audio,5)!.Label;
            c.Layers.RemoveAt(0);c.Layers.Reverse();Check(LayerHotkeys.Get(c,audio,5)!.Label==before);
            c.Layers.Add(new());LayerHotkeys.EnsureBanks(c);Check(c.Layers[^1].HotkeyBank==5);
            c.ActiveLayer=c.Layers[0].Id;var loaded=ProfileStore.Parse(JsonSerializer.Serialize(c,Catalog.Json));Check(LayerHotkeys.Get(loaded,loaded.Layers.Single(l=>l.Id==audio.Id),5)!.Label==before);
        });
        test("Atalhos: perfil antigo recebe bancos sem perder nomes, ações ou camadas",()=>{
            var c=DeckConfig.Create();var json=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(c,Catalog.Json))!;
            json.AsObject().Remove("NextHotkeyBank");json.AsObject().Remove("LayerHotkeysEnabled");foreach(var l in json["Layers"]!.AsArray())l!.AsObject().Remove("HotkeyBank");
            var loaded=ProfileStore.Parse(json.ToJsonString());Check(loaded.LayerHotkeysEnabled&&loaded.Layers[0].Actions[1].Kind=="micMute"&&loaded.Layers[1].Name=="Áudio"&&loaded.Layers[2].HotkeyBank==4);
        });
        test("Atalhos: bancos duplicados são rejeitados antes de criar colisões",()=>{
            var c=DeckConfig.Create();c.Layers[0].HotkeyBank=c.Layers[1].HotkeyBank=0;bool rejected=false;try{c.Validate();}catch(System.IO.InvalidDataException){rejected=true;}Check(rejected);
        });
        test("Atalhos: tecla fica segurada e solta a combinação original após mudar de camada",()=>{
            var events=new List<(ushort Key,bool Up)>();var c=DeckConfig.Create();var output=new HeldShortcutOutput(e=>events.AddRange(e));
            output.Press(5,LayerHotkeys.Get(c,c.Layers[2],5)!);c.ActiveLayer=c.Layers[0].Id;output.Release(5);
            Check(events.SequenceEqual(new[]{((ushort)0x12,false),((ushort)0x80,false),((ushort)0x80,true),((ushort)0x12,true)}));
        });
        test("Atalhos: duas teclas compartilham Ctrl sem soltar o modificador da outra",()=>{
            var events=new List<(ushort Key,bool Up)>();var output=new HeldShortcutOutput(e=>events.AddRange(e));
            output.Press(1,new(13,1));output.Press(2,new(14,1));output.Release(1);Check(!events.Contains(((ushort)0x11,true)));
            output.ReleaseAll();Check(events.Count(e=>e.Key==0x11&&!e.Up)==1&&events.Count(e=>e.Key==0x11&&e.Up)==1);
        });
        test("Atalhos: repetição da mesma pressão não duplica envio e liberação é idempotente",()=>{
            var events=new List<(ushort Key,bool Up)>();var output=new HeldShortcutOutput(e=>events.AddRange(e));output.Press(5,new(17,0));output.Press(5,new(17,0));output.ReleaseAll();output.ReleaseAll();Check(events.Count==2&&!output.Release(5));
        });
        test("Reserva: F17 físico é bloqueado; F17 injetado e teclas normais passam",()=>{
            var policy=new ReservedFunctionPolicy();Check(policy.Handle(0x80,true,false,true,9)==(true,true));
            Check(policy.Handle(0x80,true,true,true,9)==(false,false));Check(policy.Handle(0x41,true,false,true,9)==(false,false));Check(policy.Handle(0x7B,true,false,true,9)==(false,false));
        });
        test("Atalhos: falha de envio tenta liberar teclas e modificadores já enviados",()=>{
            var events=new List<(ushort Key,bool Up)>();int calls=0;var output=new HeldShortcutOutput(keys=>{events.AddRange(keys);if(++calls==1)throw new InvalidOperationException("envio parcial");});
            try{output.Press(1,new(17,1));}catch(InvalidOperationException){}
            Check(calls==2&&events.Contains(((ushort)0x11,true))&&events.Contains(((ushort)0x80,true))&&!output.Release(1));
        });
        test("Reserva: pausa bloqueia repetições pendentes e libera a tecla já interceptada",()=>{
            var p=new ReservedFunctionPolicy();p.Handle(0x80,true,false,true,9);Check(p.Handle(0x80,true,false,false,9)==(true,false));Check(p.Handle(0x80,false,false,false,9)==(true,true));Check(p.Handle(0x80,true,false,false,9)==(false,false));
        });
        test("Reserva: tecla solta sem pressão interceptada passa sem deixar evento preso no destino",()=>{
            var p=new ReservedFunctionPolicy();Check(p.Handle(0x80,false,false,true,9)==(false,false));Check(p.Handle(0x87,true,false,true,9)==(false,false));
        });
        test("Entrada USB identifica uma transição já bloqueada sem confundir tecla, estado ou conexão",()=>{
            var history=new ReservedKeyHistory();
            history.Add(0x81,true,uint.MaxValue-2,4);
            Check(history.Matches(0x81,true,2,4));
            Check(!history.Matches(0x81,false,2,4)&&!history.Matches(0x80,true,2,4)&&!history.Matches(0x81,true,2,5));
            Check(!history.Matches(0x81,true,40,4));
        });
        test("Uma soltura pela leitura USB destrava somente a tecla que a recebeu",()=>{
            var policy=new ReservedFunctionPolicy();
            policy.Handle(0x81,true,false,true,9);
            policy.Handle(0x80,true,false,true,9);
            policy.Release(1<<(0x81-0x7C));
            Check(policy.Handle(0x81,true,false,true,9)==(true,true));
            Check(policy.Handle(0x80,true,false,true,9)==(true,false));
        });
        test("Reserva: a primeira pressão após reconectar funciona mesmo se a soltura anterior foi perdida",()=>{
            var p=new ReservedFunctionPolicy();Check(p.Handle(0x80,true,false,true,9)==(true,true));
            p.Reset();Check(p.Handle(0x80,true,false,true,9)==(true,true));Check(p.Handle(0x80,false,false,true,9)==(true,true));
        });
    }
}
