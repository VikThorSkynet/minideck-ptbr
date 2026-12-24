using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MiniDeck;
public partial class MainWindow
{
    private Task audioActions=Task.CompletedTask;
    private readonly Dictionary<int,long> externalPresses=new();
    private readonly Dictionary<int,LayerShortcut> fallbackShortcuts=new();
    private void LoadEditor()
    {
        var slot=config.Slots().FirstOrDefault(s=>s.Id==selectedSlot)??config.Slots().First();selectedSlot=slot.Id;
        EditorTitle.Text=slot.Name;EditorLayer.Text=engine.Current.Name+" · "+LayerHotkeys.Describe(config,engine.Current,slot.Id);
        Editor.Load(config,engine.Current.Actions.GetValueOrDefault(selectedSlot)??new DeckAction());
    }
    private DeckAction ReadEditor()
    {
        var action=Editor.Read();
        if(action.Kind=="holdLayer"&&selectedSlot>12&&(selectedSlot-14)%3!=0)throw new FormatException("Enquanto segura precisa de uma tecla ou do clique do knob. Giros são pulsos curtos.");
        return action;
    }
    private void SaveActionClick(object sender,RoutedEventArgs e)
    {
        try{var action=ReadEditor();engine.Current.Actions[selectedSlot]=action;if(SaveLocal()){RenderDeck();compact?.Refresh();SetStatus(action.Name+" salva em "+engine.Current.Name+".");}}
        catch(Exception ex){SetStatus(ex.Message,true);}
    }
    private async void TestActionClick(object sender,RoutedEventArgs e)
    {
        var button=(Button)sender;
        button.IsEnabled=false;
        try {
            var action=ReadEditor();if(action.Kind=="holdLayer")throw new InvalidOperationException("Teste a camada enquanto segura usando a tecla física.");
            var shortcut=action.Kind=="none"&&config.LayerHotkeysEnabled?LayerHotkeys.Get(config,engine.Current,selectedSlot):null;
            if(action.Kind=="none"&&config.LayerHotkeysEnabled&&shortcut==null)throw new InvalidOperationException("Escolha uma ação para o knob ou para uma camada sem atalho automático disponível.");
            if(shortcut!=null||ActionRules.All(new[]{action}).Any(step=>step.Kind is "text" or "mouse"||step.Kind=="shortcut"&&string.IsNullOrWhiteSpace(step.ShortcutProcess))) {
                SetStatus("Teste em 3 segundos. Coloque o aplicativo de destino em primeiro plano…");
                await Task.Delay(3000);
                if(exitRequested)return;
            }
            if(shortcut!=null){const int testSlot=1000;externalKeys.Press(testSlot,shortcut);try{await Task.Delay(150);}finally{externalKeys.Release(testSlot);}SetStatus("Atalho enviado: "+shortcut.Label);}
            else await ExecuteAction(action,CancellationToken.None);
        }catch(OperationCanceledException){SetStatus("Sequência interrompida.");}catch(Exception ex){SetStatus(ex.Message,true);}
        finally{button.IsEnabled=true;}
    }
    internal void OnRawKey(int vk,bool down,uint time)
    {
        if(exitRequested)return;
        if(!config.LayerHotkeysEnabled){OnPhysicalKey(vk,down);return;}
        if(!CanUseRawFallback)return;

        int version=reservedKeys?.RoutingVersion??-1;
        if(reservedKeys?.WasBlocked(vk,down,time,version)==true)return;
        rawFallback.Enqueue((vk,down,time,version));
        rawFallbackTimer.Start();
    }

    private bool CanUseRawFallback=>config.BridgeEnabled&&config.BridgePrepared&&miniConnected&&!busy;

    private void DrainRawFallback()
    {
        rawFallbackTimer.Stop();
        bool missed=false;
        while(rawFallback.TryDequeue(out var key)) {
            if(exitRequested||!config.LayerHotkeysEnabled||!CanUseRawFallback||key.Version!=(reservedKeys?.RoutingVersion??-1))continue;
            // The hook normally suppresses delivery. If both routes see the transition, use it only once.
            if(reservedKeys?.WasBlocked(key.Vk,key.Down,key.Time,key.Version)==true)continue;
            if(!key.Down)reservedKeys?.ReleaseFromRaw(key.Vk);
            if(key.Down){missed=true;InputLog.Missed(store.Folder,config,engine.Current,key.Vk);}
            OnPhysicalKey(key.Vk,key.Down,fromRawFallback:true);
        }
        if(missed)reservedKeys?.Reinstall();
    }

    private void ClearRawFallback()
    {
        rawFallbackTimer.Stop();
        rawFallback.Clear();
        fallbackShortcuts.Clear();
    }

    internal async void OnPhysicalKey(int vk,bool down,bool fromRawFallback=false)
    {
        var slot=config.Slots().FirstOrDefault(s=>config.TriggerVk(s.Id)==vk);
        if(slot==null)return;
        try {
            if(!down)ReleaseExternalKey(slot.Id);
            if(fallbackShortcuts.Remove(slot.Id,out var pending)&&!down&&config.BridgeEnabled&&!busy) {
                PressExternalKey(slot.Id,pending);ReleaseExternalKey(slot.Id);
            }
            ShowPhysicalKey(slot.Id,down);
            if(!config.BridgeEnabled||busy){if(down)SetStatus(slot.Name+" recebida · ações pausadas.");return;}
            if(down&&config.LayerHotkeysEnabled&&(engine.Current.Actions.GetValueOrDefault(slot.Id)?.Kind??"none")=="none") {
                var shortcut=LayerHotkeys.Get(config,engine.Current,slot.Id);
                if(shortcut==null){SetStatus(slot.Id>12?"Knob sem ação: escolha uma função ou Atalho de teclado.":"Esta camada não tem atalho F automático disponível. Configure uma ação ou um atalho manual.");return;}
                if(fromRawFallback) {
                    // The plain key also reached Windows. Wait for its release, or it would cut this shortcut short.
                    fallbackShortcuts[slot.Id]=shortcut;
                    SetStatus(slot.Name+" → "+shortcut.Label+" · "+engine.Current.Name+" · leitura USB");
                    return;
                }
                PressExternalKey(slot.Id,shortcut);SetStatus(slot.Name+" → "+shortcut.Label+" · "+engine.Current.Name);return;
            }
            string previousLayer=config.ActiveLayer;
            var action=engine.Handle(slot.Id,down);
            if(config.ActiveLayer!=previousLayer)QueueProfileSave();
            if(action!=null)await ExecuteAction(action,CancellationToken.None,slot.Name+" · ");
            else if(down)SetStatus(slot.Name+" · camada "+engine.Current.Name);
        }catch(OperationCanceledException){SetStatus("Sequência interrompida.");}catch(Exception ex){SetStatus(ex.Message,true);}
    }
    private void ShowPhysicalKey(int slot,bool down)
    {
        if(exitRequested)return;
        compact?.Pulse(slot,down);
        if(!down||!IsVisible||WindowState==WindowState.Minimized||!slotButtons.TryGetValue(slot,out var button))return;
        button.Background=Color("#3A7566");
        var timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(250)};
        timer.Tick+=(_,_)=>{timer.Stop();if(slotButtons.TryGetValue(slot,out var current)&&current==button)current.Background=Color(slot==selectedSlot?"#243D46":"#1B293C");};
        timer.Start();
    }
    private async Task ExecuteAction(DeckAction action,CancellationToken token,string prefix="")
    {
        token.ThrowIfCancellationRequested();string message=action.Name;
        if(action.Kind=="soundPlay")message=sounds.Play(action);
        else if(action.Kind.StartsWith("sound",StringComparison.Ordinal)){message=sounds.Adjust(action);SaveLocal();RefreshSoundControls();}
        else if(action.Kind.StartsWith("mic")||action.Kind.StartsWith("output")||action.Kind.StartsWith("app")) {
            var pending=audioActions.ContinueWith(_=>audio.Adjust(action),token,TaskContinuationOptions.None,TaskScheduler.Default);
            audioActions=pending;
            message=await pending;
        }
        else switch(action.Kind) {
            case "shortcut":
                if(string.IsNullOrWhiteSpace(action.ShortcutProcess))await InputSender.ShortcutAsync(action.Value,token);
                else await WindowShortcut.Send(this,action.ShortcutProcess,action.Value,token);
                break;
            case "media":InputSender.Media(action.Value);break;
            case "text":InputSender.Text(action.Value);break;
            case "mouse":InputSender.Mouse(action.Value);break;
            case "open":Process.Start(new ProcessStartInfo(action.Value){UseShellExecute=true});break;
            case "program":
                var start=new ProcessStartInfo(action.Value,action.Arguments){UseShellExecute=true};
                if(!string.IsNullOrWhiteSpace(action.WorkingDirectory))start.WorkingDirectory=action.WorkingDirectory;
                Process.Start(start);break;
            case "delay":await Task.Delay(action.DelayMs,token);break;
            case "cancelMacro":sequences.Cancel();message="Interrupção da sequência solicitada.";break;
            case "nextLayer":case "previousLayer":
                int i=config.Layers.IndexOf(engine.Current),count=config.Layers.Count;engine.Select(config.Layers[(i+(action.Kind=="nextLayer"?1:count-1))%count].Id);QueueProfileSave();message="Camada "+engine.Current.Name;break;
            case "layer":engine.Select(action.Target);QueueProfileSave();message="Camada "+engine.Current.Name;break;
            case "led":
                int layer=int.Parse(action.Target),mode=int.Parse(action.Value);
                bool applied=await WithDevice(async device=>{await Task.Run(()=>{device.Connect();if(device.ReportId==0&&layer!=1)throw new InvalidOperationException("Esta versão só aceita a camada 1.");device.Send(Protocol.Led(layer,mode,device.ReportId));});});
                if(!applied)throw new IOException("Não foi possível aplicar o modo de LED. Confira a conexão.");config.LedModes[layer]=mode;SaveLocal();RefreshLedSelection();message="LED: modo "+mode+" enviado.";break;
            case "sequence":
                try {
                    StopSequenceButton.Visibility=Visibility.Visible;compact?.SetSequenceRunning(true);
                    await sequences.Run(action,(step,cancellation)=>ExecuteAction(step,cancellation),(done,total)=>SetStatus(action.Name+$" · passo {done}/{total}"));
                    message=action.Name+" concluída.";
                }finally{StopSequenceButton.Visibility=Visibility.Collapsed;compact?.SetSequenceRunning(false);}break;
            case "none":message="Esta entrada ainda não tem ação.";break;
            default:throw new InvalidOperationException("Esta ação não pode ser testada sem pressionar uma tecla física.");
        }
        if(!exitRequested)SetStatus(prefix+message);
    }
    private void StopSequenceClick(object sender,RoutedEventArgs e)=>sequences.Cancel();
    private void UpdateInputRouting()
    {
        bool active=config.LayerHotkeysEnabled&&config.BridgeEnabled&&config.BridgePrepared&&miniConnected&&!busy;
        reservedKeys?.Configure(active,Math.Min(12,config.KeyCount+config.KnobCount*3));
        if(!active){ClearRawFallback();ReleaseExternalKeys();}
    }
    private void PressExternalKey(int slot,LayerShortcut shortcut)
    {
        externalKeys.Release(slot); // A quick second tap may arrive before the first one is let go.
        externalPresses[slot]=Environment.TickCount64;
        externalKeys.Press(slot,shortcut);
    }
    private async void ReleaseExternalKey(int slot)
    {
        if(!externalKeys.IsHeld(slot))return;
        long pressed=externalPresses.GetValueOrDefault(slot);
        try {
            long wait=pressed+InputSender.MinimumHoldMs-Environment.TickCount64;
            if(wait>0)await Task.Delay((int)wait);
            if(externalPresses.GetValueOrDefault(slot)==pressed)externalKeys.Release(slot);
        }catch(Exception e){if(!exitRequested)SetStatus(e.Message,true);}
    }
    private void ReleaseExternalKeys()
    {
        try{externalKeys.ReleaseAll();}catch(Exception e){SetStatus(e.Message,true);}
    }
    private void LayerHotkeysChanged(object sender,RoutedEventArgs e)
    {
        if(!ready)return;ReleaseExternalKeys();engine.ReleaseAll();config.LayerHotkeysEnabled=LayerHotkeysBox.IsChecked==true;
        UpdateInputRouting();RenderDeck();LoadEditor();RefreshBridge();SaveLocal();
        SetStatus(config.LayerHotkeysEnabled?"Atalhos exclusivos ativados. Cadastre a combinação mostrada em cada camada no programa de destino.":"Modo compartilhado ativado: os F13–F24 originais voltam a passar.");
    }
    private void RefreshSoundControls()
    {
        updatingSoundControls=true;
        SoundMasterSlider.Value=config.SoundMasterVolume;
        SoundMasterLabel.Text="Sons · "+(config.SoundMuted?"mudo":config.SoundMasterVolume+"%")+(sounds.ActiveCount>0?" · "+sounds.ActiveCount+" tocando":"");
        StopSoundsButton.IsEnabled=sounds.ActiveCount>0;
        compact?.SetSoundState(sounds.ActiveCount,config.SoundMasterVolume,config.SoundMuted);
        updatingSoundControls=false;
    }
    private void SoundMasterChanged(object sender,RoutedPropertyChangedEventArgs<double> e)
    {
        if(!ready||updatingSoundControls)return;sounds.SetVolume((int)Math.Round(e.NewValue));RefreshSoundControls();SaveLocal();
    }
    private void StopSounds(){sounds.StopAll();RefreshSoundControls();SetStatus("Todos os sons foram parados.");}
    private void StopSoundsClick(object sender,RoutedEventArgs e)=>StopSounds();
    private void AddSoundsLayerClick(object sender,RoutedEventArgs e)
    {
        if(config.Layers.Count>=100){SetStatus("O limite é de 100 camadas.",true);return;}
        var layer=SoundboardTemplates.Create(config);config.Layers.Add(layer);selectedSlot=1;engine.Select(layer.Id);LoadEditor();SaveLocal();
        SetStatus("Camada de sons criada. Escolha uma tecla, selecione Sons · tocar arquivo MP3 / WAV e clique em Escolher som. O knob já controla o volume dos sons.");
    }
}
