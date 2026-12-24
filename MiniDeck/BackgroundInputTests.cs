using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace MiniDeck;

internal static class BackgroundInputTests
{
    public static int Run(string report)
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var checks=new List<string>();
        var samples=new List<double>();
        var profile=new ProfileStore(Path.Combine(Path.GetTempPath(),"MiniDeck-background-"+Guid.NewGuid().ToString("N")));
        using var scanAllowed=new ManualResetEventSlim(true);
        using var scanStarted=new ManualResetEventSlim();
        int deviceCount=1;
        var previousWindow=GetForegroundWindow();
        app.Startup+=async (_,_)=>{
            MainWindow? deck=null;
            Window? target=null;
            Exception? error=null;
            try {
                var config=DeckConfig.Create();
                config.BridgeEnabled=config.BridgePrepared=config.StartInTray=true;
                int[] banks={14,15,12};
                for(int i=0;i<config.Layers.Count;i++) {
                    config.Layers[i].HotkeyBank=banks[i];
                    config.Layers[i].Actions[5]=new DeckAction();
                }
                profile.Save(config);
                deck=new MainWindow(profile,()=>{
                    scanStarted.Set();
                    if(!scanAllowed.Wait(TimeSpan.FromSeconds(8)))throw new TimeoutException("A verificação USB de teste excedeu o tempo limite.");
                    return Volatile.Read(ref deviceCount);
                });
                app.MainWindow=deck;
                deck.ShowTray();
                await WaitFor(()=>deck.ConnectionText.Text.Contains("Mini teclado conectado",StringComparison.Ordinal));
                Check(deck.StartInTray&&!deck.IsVisible,"Inicialização na bandeja já recebe a confirmação do USB");

                var observed=new List<(int Key,bool Down,long At)>();
                var message=new TextBlock{Text="Teste de atalhos do MiniDeck",Margin=new Thickness(22)};
                target=new Window{Title="MiniDeck · Verificação de atalhos",Content=message,Width=335,Height=110,WindowStartupLocation=WindowStartupLocation.CenterScreen};
                var receiverHandle=new WindowInteropHelper(target).EnsureHandle();
                var source=HwndSource.FromHwnd(receiverHandle)!;
                source.AddHook((IntPtr hwnd,int msg,IntPtr wParam,IntPtr lParam,ref bool handled)=>{
                    if(msg is 0x100 or 0x101 or 0x104 or 0x105) {
                        int key=(int)wParam;
                        if(key is 0x80 or 0x86){observed.Add((key,msg is 0x100 or 0x104,Stopwatch.GetTimestamp()));handled=true;}
                    }
                    return IntPtr.Zero;
                });
                target.Show();
                target.Activate();
                if(GetForegroundWindow()!=receiverHandle&&(!SetForegroundWindow(receiverHandle)||GetForegroundWindow()!=receiverHandle))
                    await WindowShortcut.RunAsGlobalHotkey(source,()=>SetForegroundWindow(receiverHandle),CancellationToken.None);
                await WaitFor(()=>GetForegroundWindow()==receiverHandle);

                scanStarted.Reset();
                scanAllowed.Reset();
                await WaitFor(()=>scanStarted.IsSet);
                for(int i=0;i<100;i++) {
                    int before=observed.Count;
                    long start=Stopwatch.GetTimestamp();
                    AssertFocus();
                    deck.OnPhysicalKey(0x80,true);
                    deck.OnPhysicalKey(0x80,false);
                    await WaitFor(()=>observed.Count>=before+2);
                    var down=observed[before];var up=observed[before+1];
                    Require(observed.Count==before+2&&down.Key==0x80&&down.Down&&up.Key==0x80&&!up.Down,"O par F17 chegou incompleto, duplicado ou fora de ordem.");
                    samples.Add(Stopwatch.GetElapsedTime(start,down.At).TotalMilliseconds);
                }
                Check(!scanAllowed.IsSet,"100 pressões e solturas chegam à janela em foco durante uma verificação USB bloqueada");
                scanAllowed.Set();

                AssertFocus();
                deck.OnPhysicalKey(0x81,true);
                deck.OnPhysicalKey(0x81,false);
                int next=observed.Count;
                deck.OnPhysicalKey(0x80,true);
                await WaitFor(()=>observed.Count>next);
                Require(observed[next].Key==0x86&&observed[next].Down,"A nova camada não enviou F23.");
                await WaitFor(()=>profile.Load().ActiveLayer==config.Layers[1].Id);
                Check(!deck.IsVisible,"Troca de camada em segundo plano muda o atalho e salva a camada");

                Volatile.Write(ref deviceCount,0);
                AssertFocus();
                deck.OnMiniDeviceChanged();
                await WaitFor(()=>observed.Count>next+1&&deck.ConnectionText.Text.Contains("desconectado",StringComparison.Ordinal));
                Check(observed[next+1].Key==0x86&&!observed[next+1].Down,"Desconectar durante uma pressão libera o atalho enviado");
                Volatile.Write(ref deviceCount,1);
                deck.OnMiniDeviceChanged();
                await WaitFor(()=>deck.ConnectionText.Text.Contains("Mini teclado conectado",StringComparison.Ordinal));
                AssertFocus();
                deck.OnPhysicalKey(0x80,true);
                deck.OnPhysicalKey(0x80,false);
                await WaitFor(()=>observed.Count>next+3);
                Check(observed[next+2].Key==0x86&&observed[next+2].Down&&observed[next+3].Key==0x86&&!observed[next+3].Down,"Primeiro toque após reconectar chega completo");

                deck.KeyGrid.Children.OfType<Button>().ElementAt(5).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                deck.TestActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(deck.ActiveText.Text=="Em uso: "+config.Layers[2].Name,"O botão Testar ação executa a mudança de camada imediatamente");

                int beforeFallback=observed.Count;
                deck.OnRawKey(0x80,true,1000);
                await WaitFor(()=>deck.StatusText.Text.Contains("leitura USB",StringComparison.Ordinal));
                Require(observed.Count==beforeFallback,"A reserva enviou o atalho antes de a tecla física ser solta.");
                deck.OnRawKey(0x80,false,1050);
                await WaitFor(()=>observed.Count>=beforeFallback+2);
                await Task.Delay(120);
                Check(observed.Count==beforeFallback+2&&observed[beforeFallback].Down&&!observed[beforeFallback+1].Down,"Sem isolamento, a leitura USB envia uma única vez o atalho da camada em uso");
                Check(Stopwatch.GetElapsedTime(observed[beforeFallback].At,observed[beforeFallback+1].At).TotalMilliseconds>=50,"O atalho dura o bastante para o OBS perceber");
                Check(File.ReadAllText(Path.Combine(profile.Folder,InputLog.FileName)).Contains("F17",StringComparison.Ordinal),"A falha de isolamento fica registrada para diagnóstico");

                AssertFocus();
                deck.OnRawKey(0x81,true,1100);
                deck.OnRawKey(0x81,false,1150);
                await WaitFor(()=>profile.Load().ActiveLayer==config.Layers[0].Id);
                Check(deck.ActiveText.Text=="Em uso: "+config.Layers[0].Name&&!deck.IsVisible,
                    "Tecla 6 troca de camada pela leitura USB com isolamento ativo, mesmo sem evento do hook");

                void AssertFocus()=>Require(GetForegroundWindow()==receiverHandle&&!deck.IsVisible,"A janela de teste perdeu o foco durante o envio.");
                void Check(bool value,string label){Require(value,label);checks.Add(label);}
            }catch(Exception e){error=e;}
            finally {
                scanAllowed.Set();
                deck?.ShutdownForUpdate();
                target?.Close();
                if(previousWindow!=IntPtr.Zero)SetForegroundWindow(previousWindow);
                File.Delete(profile.FilePath);
                File.Delete(profile.FilePath+".bak");
                File.Delete(Path.Combine(profile.Folder,InputLog.FileName));
                if(Directory.Exists(profile.Folder))Directory.Delete(profile.Folder);
                var sorted=samples.Order().ToArray();
                File.WriteAllText(report,JsonSerializer.Serialize(new {
                    Passed=checks.Count,Failed=error==null?0:1,Checks=checks,Error=error?.ToString(),
                    LatencyMs=sorted.Length==0?null:new { Samples=sorted.Length,Median=Math.Round(sorted[sorted.Length/2],2),P95=Math.Round(sorted[(int)Math.Ceiling(sorted.Length*.95)-1],2),Max=Math.Round(sorted[^1],2) },
                    Note="Pressões simuladas na entrada do MiniDeck. A janela em foco recebe os eventos nativos via SendInput. Verificação USB e reconexão simuladas. Sem alterações no teclado ou no perfil de uso."
                },Catalog.Json));
                app.Shutdown(error==null?0:1);
            }
        };
        return app.Run();
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var timer=Stopwatch.StartNew();
        while(!condition()) {
            if(timer.Elapsed>=TimeSpan.FromSeconds(5))throw new TimeoutException("O evento esperado não chegou à janela de teste.");
            await Task.Delay(5);
        }
    }
    private static void Require(bool value,string message){if(!value)throw new InvalidOperationException(message);}
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
}
