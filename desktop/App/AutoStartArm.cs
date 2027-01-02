namespace Verba;

internal enum ArmPhase { Disarmed, Armed, Countdown, Verifying }
internal enum ArmAction { None, BeginCountdown, FireStart, FallbackManual }

// RAM-only, local-only, one-shot auto-start state machine.
// Never persists to disk, never rearms automatically, never accepts remote IPC arming.
internal sealed class AutoStartArm {
    internal const long ArmExpiryMs=5*60*1000L;
    internal const long CountdownMs=3000L;

    internal ArmPhase Phase {get;private set;}=ArmPhase.Disarmed;
    internal QuickScope? Scope {get;private set;}
    internal long ArmedAt {get;private set;}=-1;
    internal long ExpiresAt {get;private set;}=-1;
    internal long CountdownAt {get;private set;}=-1;
    internal string LastNotice {get;private set;}="";
    internal bool IsActive=>Phase!=ArmPhase.Disarmed;
    internal bool IsArmed=>Phase==ArmPhase.Armed;
    internal bool IsCountdown=>Phase==ArmPhase.Countdown;
    internal bool IsVerifying=>Phase==ArmPhase.Verifying;
    internal bool IsPendingStart=>Phase is ArmPhase.Countdown or ArmPhase.Verifying;
    internal string StateName=>Phase switch {
        ArmPhase.Armed=>"ARMED",
        ArmPhase.Countdown=>"COUNTDOWN",
        ArmPhase.Verifying=>"VERIFYING",
        _=>"DISARMED"
    };

    internal int RemainingArmSeconds(long now)=>
        Phase==ArmPhase.Armed && ExpiresAt>now
            ?(int)Math.Ceiling((ExpiresAt-now)/1000.0)
            :0;

    internal int RemainingCountdownSeconds(long now)=>
        Phase==ArmPhase.Countdown && CountdownAt>=0
            ?Math.Clamp((int)Math.Ceiling((CountdownMs-Math.Max(0,now-CountdownAt))/1000.0),1,3)
            :0;

    internal bool Arm(QuickScope? scope,bool consentAcknowledged,bool prereqsOk,long now,out string error){
        error="";
        if(Phase!=ArmPhase.Disarmed){error="Auto-start is already armed.";return false;}
        if(!consentAcknowledged){error="Confirm participant consent before arming.";return false;}
        if(!prereqsOk || scope==null || !scope.Clear || scope.Source.Root.App!="system"){
            error="Select a verified output, microphone, language, and duration in System audio mode first.";
            return false;
        }
        Phase=ArmPhase.Armed;
        Scope=scope;
        ArmedAt=now;
        ExpiresAt=now+ArmExpiryMs;
        CountdownAt=-1;
        LastNotice="";
        return true;
    }

    internal void Cancel(string notice="One-shot auto-start cancelled."){
        if(Phase==ArmPhase.Disarmed)return;
        Reset(notice);
    }

    internal void CompleteOneShot()=>Reset("");
    internal void ClearNotice()=>LastNotice="";

    void Reset(string notice){
        Phase=ArmPhase.Disarmed;
        Scope=null;
        ArmedAt=-1;
        ExpiresAt=-1;
        CountdownAt=-1;
        LastNotice=notice;
    }

    internal ArmAction Tick(long now,QuickScope? currentScope,bool prereqsOk,bool duplexOffer,
        bool watchFresh,bool windowVisibleActive,out QuickScope? readyScope,out string? fallbackReason){
        readyScope=null;fallbackReason=null;
        if(Phase==ArmPhase.Disarmed)return ArmAction.None;

        if(Phase==ArmPhase.Verifying){
            // FireStart already emitted once on Countdown -> Verifying. Keep visible & cancellable
            // until actual capture starts or aborts; fail closed immediately if window focus is lost.
            if(!windowVisibleActive){
                fallbackReason="Auto-start cancelled: main window lost focus during verification. Review and press Start manually.";
                Reset(fallbackReason);
                return ArmAction.FallbackManual;
            }
            if(!prereqsOk){
                fallbackReason="Auto-start cancelled during verification. Review and press Start manually.";
                Reset(fallbackReason);
                return ArmAction.FallbackManual;
            }
            return ArmAction.None;
        }

        if(!prereqsOk || Scope==null || currentScope==null || Scope!=currentScope){
            fallbackReason="Auto-start disarmed: devices, language, scope, or session state changed. Review and press Start manually.";
            Reset(fallbackReason);
            return ArmAction.FallbackManual;
        }

        if(Phase==ArmPhase.Armed){
            if(now<ArmedAt || now>=ExpiresAt){
                fallbackReason="Auto-start expired after 5 minutes without a meeting. Review and press Start manually.";
                Reset(fallbackReason);
                return ArmAction.FallbackManual;
            }
            if(duplexOffer && watchFresh){
                Phase=ArmPhase.Countdown;
                CountdownAt=now;
                return ArmAction.BeginCountdown;
            }
            return ArmAction.None;
        }

        // Countdown phase: must stay visible+active with fresh duplex metadata for full 3s.
        if(!windowVisibleActive){
            fallbackReason="Auto-start cancelled: main window was not visible and active. Review and press Start manually.";
            Reset(fallbackReason);
            return ArmAction.FallbackManual;
        }
        if(!watchFresh){
            fallbackReason="Auto-start cancelled: meeting audio activity ended or became unavailable. Review and press Start manually.";
            Reset(fallbackReason);
            return ArmAction.FallbackManual;
        }
        if(now<CountdownAt){
            fallbackReason="Auto-start cancelled: system clock changed. Review and press Start manually.";
            Reset(fallbackReason);
            return ArmAction.FallbackManual;
        }
        if(now-CountdownAt>=CountdownMs){
            readyScope=Scope;
            // Transition Countdown -> Verifying (strictly one-shot: never re-fires FireStart;
            // stays visibly cancellable until actual capture starts or aborts).
            Phase=ArmPhase.Verifying;
            return ArmAction.FireStart;
        }
        return ArmAction.None;
    }
}
