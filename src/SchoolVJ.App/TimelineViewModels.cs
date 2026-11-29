using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using SchoolVJ.Core;

namespace SchoolVJ.App;

public abstract class TObservable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public sealed class TimelineKeyframeVM : TObservable
{
    public TimelineKeyframeVM(Keyframe k, Action<TimelineKeyframeVM> onMoved, Action<TimelineKeyframeVM> onDelete)
    {
        _time = k.Time;
        _value = k.Value;
        OnMoved = onMoved;
        OnDelete = onDelete;
    }

    public Action<TimelineKeyframeVM> OnMoved { get; }
    public Action<TimelineKeyframeVM> OnDelete { get; }

    private double _time;
    public double Time
    {
        get => _time;
        set
        {
            if (Set(ref _time, Math.Max(0, value)))
                OnMoved(this);
        }
    }

    private float _value;
    public float Value
    {
        get => _value;
        set
        {
            if (Set(ref _value, value))
                OnMoved(this);
        }
    }

    public Keyframe ToKeyframe() => new(Time, Value);
}

public sealed class TimelineTrackVM : TObservable
{
    private readonly Action _onChanged;

    public TimelineTrackVM(string name, AnimatedParam param, Action onChanged)
    {
        Name = name;
        Param = param;
        _onChanged = onChanged;
        Sync();
    }

    public string Name { get; }
    public AnimatedParam Param { get; }
    public ObservableCollection<TimelineKeyframeVM> Keyframes { get; } = new();

    private bool _hasTrack;
    public bool HasTrack
    {
        get => _hasTrack;
        set => Set(ref _hasTrack, value);
    }

    private float _min;
    public float Min
    {
        get => _min;
        set => Set(ref _min, value);
    }

    private float _max;
    public float Max
    {
        get => _max;
        set => Set(ref _max, value);
    }

    public void Sync()
    {
        Keyframes.Clear();
        var t = Param.Track;
        HasTrack = t is { Keys.Count: > 0 };
        if (t is not null)
        {
            foreach (var k in t.Keys.OrderBy(k => k.Time))
                Keyframes.Add(new TimelineKeyframeVM(k, _ => Commit(), vm => Remove(vm)));
        }
        Min = float.IsFinite(Param.Min) ? Param.Min : -1f;
        Max = float.IsFinite(Param.Max) ? Param.Max : 1f;
        Raise(nameof(Keyframes));
    }

    public void AddAt(double time)
    {
        EnsureTrack();
        float v = Param.Evaluate(time);
        var keys = Param.Track!.Keys;
        keys.Add(new Keyframe(time, v));
        keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        Commit();
    }

    public void Remove(TimelineKeyframeVM vm)
    {
        var t = Param.Track;
        if (t is null) return;
        t.Keys.RemoveAll(k => Math.Abs(k.Time - vm.Time) < 1e-6 && Math.Abs(k.Value - vm.Value) < 1e-4);
        if (t.Keys.Count == 0) Param.Track = null;
        Commit();
    }

    private void EnsureTrack()
    {
        if (Param.Track is null) Param.Track = new AnimationTrack();
    }

    private void Commit()
    {
        var t = Param.Track;
        if (t is not null) t.Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        Sync();
        _onChanged();
    }
}
