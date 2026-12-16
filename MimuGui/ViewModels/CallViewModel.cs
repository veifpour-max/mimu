using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using LocalMimu.Models;

namespace MimuGui.ViewModels;

public class CallViewModel : ViewModelBase
{
    private const int OutgoingTimeoutSeconds = 45;
    private const int IncomingTimeoutSeconds = 60;
    private const int ConnectingTimeoutSeconds = 30;

    private CallService? _call;
    private Func<Guid, string>? _resolveName;

    private readonly DispatcherTimer _durationTimer;
    private readonly DispatcherTimer _timeoutTimer;
    private readonly DispatcherTimer _toastTimer;

    private DateTime _connectedAt;
    private CallState _state = CallState.Idle;
    private Guid _peerId = Guid.Empty;
    private string _peerName = "";
    private string _peerInitial = "?";
    private string _durationText = "00:00";
    private bool _isMuted;
    private string _toastText = "";
    private bool _isToastVisible;

    public CallViewModel()
    {
        _durationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _durationTimer.Tick += (_, _) => UpdateDuration();

        _timeoutTimer = new DispatcherTimer();
        _timeoutTimer.Tick += (_, _) => OnTimeout();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            IsToastVisible = false;
        };
    }

    public CallState State
    {
        get => _state;
        private set
        {
            if (!SetProperty(ref _state, value)) return;
            OnPropertyChanged(nameof(IsCallVisible));
            OnPropertyChanged(nameof(IsIncoming));
            OnPropertyChanged(nameof(IsOutgoing));
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(IsInCall));
            OnPropertyChanged(nameof(CanToggleMute));
            OnPropertyChanged(nameof(CanStartCall));
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public Guid PeerId
    {
        get => _peerId;
        private set => SetProperty(ref _peerId, value);
    }

    public string PeerName
    {
        get => _peerName;
        private set => SetProperty(ref _peerName, value);
    }

    public string PeerInitial
    {
        get => _peerInitial;
        private set => SetProperty(ref _peerInitial, value);
    }

    public string DurationText
    {
        get => _durationText;
        private set => SetProperty(ref _durationText, value);
    }

    public bool IsMuted
    {
        get => _isMuted;
        set => SetProperty(ref _isMuted, value);
    }

    public string ToastText
    {
        get => _toastText;
        private set => SetProperty(ref _toastText, value);
    }

    public bool IsToastVisible
    {
        get => _isToastVisible;
        private set => SetProperty(ref _isToastVisible, value);
    }

    public bool IsCallVisible => State != CallState.Idle;
    public bool IsIncoming => State == CallState.IncomingRinging;
    public bool IsOutgoing => State == CallState.OutgoingRinging;
    public bool IsActive => State == CallState.Connecting || State == CallState.InCall;
    public bool IsInCall => State == CallState.InCall;
    public bool CanToggleMute => State == CallState.InCall;
    public bool CanStartCall => State == CallState.Idle;

    public string StatusText => State switch
    {
        CallState.IncomingRinging => "Входящий звонок",
        CallState.OutgoingRinging => "Звоним...",
        CallState.Connecting => "Соединение...",
        CallState.InCall => "В звонке",
        _ => ""
    };

    public void Attach(CallService call, Func<Guid, string> resolveName)
    {
        Detach();
        _call = call;
        _resolveName = resolveName;
        _call.OnStateChanged += HandleStateChanged;
        _call.OnIncomingCall += HandleIncomingCall;
        _call.OnCallEnded += HandleCallEnded;
    }

    public void Detach()
    {
        if (_call != null)
        {
            _call.OnStateChanged -= HandleStateChanged;
            _call.OnIncomingCall -= HandleIncomingCall;
            _call.OnCallEnded -= HandleCallEnded;
            _call = null;
        }
        _resolveName = null;
        Reset();
    }

    public async Task StartCallAsync(User peer)
    {
        if (_call == null)
        {
            ShowToast("Нет соединения с сервером");
            return;
        }
        if (State != CallState.Idle || peer == null)
        {
            return;
        }

        SetPeer(peer.Id, string.IsNullOrWhiteSpace(peer.Name) ? peer.Username : peer.Name);
        ApplyState(CallState.OutgoingRinging);

        try
        {
            await _call.StartCallAsync(peer.Id);
        }
        catch
        {
            try { await _call.HangupAsync("ERROR"); } catch { }
            Reset();
            ShowToast("Не удалось начать звонок");
        }
    }

    public async Task AcceptAsync()
    {
        if (_call == null || State != CallState.IncomingRinging)
        {
            return;
        }

        try
        {
            await _call.AcceptCallAsync();
        }
        catch
        {
            try { await _call.HangupAsync("ERROR"); } catch { }
            Reset();
            ShowToast("Не удалось принять звонок");
        }
    }

    public void Decline()
    {
        _ = HangupInternalAsync("DECLINED");
    }

    public void Hangup()
    {
        _ = HangupInternalAsync("HANGUP");
    }

    public void ToggleMute()
    {
        if (CanToggleMute)
        {
            IsMuted = !IsMuted;
            _call?.SetMute(IsMuted);
        }
    }

    private async Task HangupInternalAsync(string reason)
    {
        if (_call == null)
        {
            Reset();
            return;
        }

        try
        {
            await _call.HangupAsync(reason);
        }
        catch
        {
            Reset();
            ShowToast("Соединение потеряно");
        }
    }

    private void HandleStateChanged(CallState state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_call == null) return;

            if (state == CallState.IncomingRinging || state == CallState.Connecting || state == CallState.OutgoingRinging)
            {
                var call = _call;
                if (call != null && PeerId == Guid.Empty)
                {
                    SetPeer(call.PeerUserId, _resolveName?.Invoke(call.PeerUserId) ?? "Неизвестный");
                }
            }
            ApplyState(state);
        });
    }

    private void HandleIncomingCall(Guid callId, Guid senderId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_call == null) return;

            SetPeer(senderId, _resolveName?.Invoke(senderId) ?? "Неизвестный");
            ApplyState(CallState.IncomingRinging);
        });
    }

    private void HandleCallEnded(string reason)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_call == null) return;

            if (reason == "DETACHED")
            {
                Reset();
                return;
            }

            if (State != CallState.Idle)
            {
                ApplyState(CallState.Idle);
            }
            ShowToast(ReasonText(reason));
        });
    }

    private void ApplyState(CallState state)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyState(state));
            return;
        }

        State = state;
        _timeoutTimer.Stop();

        switch (state)
        {
            case CallState.IncomingRinging:
                _durationTimer.Stop();
                DurationText = "00:00";
                IsMuted = false;
                StartTimeout(IncomingTimeoutSeconds);
                break;

            case CallState.OutgoingRinging:
                _durationTimer.Stop();
                DurationText = "00:00";
                IsMuted = false;
                StartTimeout(OutgoingTimeoutSeconds);
                break;

            case CallState.Connecting:
                _durationTimer.Stop();
                DurationText = "00:00";
                StartTimeout(ConnectingTimeoutSeconds);
                break;

            case CallState.InCall:
                _connectedAt = DateTime.UtcNow;
                UpdateDuration();
                _durationTimer.Start();
                break;

            case CallState.Idle:
                _durationTimer.Stop();
                Reset();
                break;
        }
    }

    private void StartTimeout(int seconds)
    {
        _timeoutTimer.Stop();
        _timeoutTimer.Interval = TimeSpan.FromSeconds(seconds);
        _timeoutTimer.Start();
    }

    private void OnTimeout()
    {
        _timeoutTimer.Stop();

        switch (State)
        {
            case CallState.OutgoingRinging:
            case CallState.Connecting:
                _ = HangupInternalAsync("TIMEOUT");
                break;
            case CallState.IncomingRinging:
                _ = HangupInternalAsync("MISSED");
                break;
        }
    }

    private void UpdateDuration()
    {
        var elapsed = DateTime.UtcNow - _connectedAt;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        DurationText = elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    private void SetPeer(Guid id, string name)
    {
        PeerId = id;
        PeerName = string.IsNullOrWhiteSpace(name) ? "Аноним" : name;
        PeerInitial = char.ToUpperInvariant(PeerName[0]).ToString();
    }

    private void Reset()
    {
        _timeoutTimer.Stop();
        _durationTimer.Stop();
        _toastTimer.Stop();
        State = CallState.Idle;
        PeerId = Guid.Empty;
        PeerName = "";
        PeerInitial = "?";
        DurationText = "00:00";
        IsMuted = false;
        IsToastVisible = false;
    }

    private void ShowToast(string text)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowToast(text));
            return;
        }

        ToastText = text;
        IsToastVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static string ReasonText(string reason) => reason switch
    {
        "BUSY" => "Абонент занят",
        "USER_OFFLINE" => "Абонент не в сети",
        "DECLINED" => "Звонок отклонён",
        "TIMEOUT" => "Нет ответа",
        "MISSED" => "Пропущенный звонок",
        "CONNECTION_LOST" => "Соединение потеряно",
        "ERROR" => "Не удалось выполнить звонок",
        "HANGUP" => "Звонок завершён",
        "REMOTE_HANGUP" => "Собеседник завершил звонок",
        _ => "Звонок завершён"
    };
}
