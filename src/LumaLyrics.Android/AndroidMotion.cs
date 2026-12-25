using Android.Animation;
using Android.Graphics;
using Android.Views;
using Android.Views.Animations;
using Android.Widget;
using System.Runtime.CompilerServices;

namespace LumaLyrics.Android;

internal static class AndroidMotion
{
    public static PathInterpolator EmphasizedDecelerate { get; } = new(.22f, 1f, .36f, 1f);
    public static PathInterpolator StandardEase { get; } = new(.2f, 0f, 0f, 1f);
    public static LinearInterpolator Linear { get; } = new();
    public static bool SystemEnabled => ValueAnimator.AreAnimatorsEnabled();
    private static readonly ConditionalWeakTable<View, object> pressScales = new();
    private static readonly ConditionalWeakTable<ValueAnimator, StrongBox<int>> ProgressTargets = new();

    public static void AttachPressScale(View view, float pressedScale = .95f, long durationMs = 100)
    {
        pressScales.Add(view, new object());
        view.Touch += (_, args) =>
        {
            if (args.Event?.ActionMasked is MotionEventActions.Down or MotionEventActions.Up or MotionEventActions.Cancel)
            {
                bool pressed = args.Event.ActionMasked == MotionEventActions.Down;
                if (SystemEnabled)
                    AnimateScale(view, pressed ? pressedScale : 1f, durationMs);
                else
                    ResetPress(view);
            }
            args.Handled = false;
        };
        view.ViewDetachedFromWindow += (_, _) => ResetPress(view);
    }

    public static void ResetPressScales(View view)
    {
        if (pressScales.TryGetValue(view, out _)) ResetPress(view);
        if (view is ViewGroup group)
            for (int i = 0; i < group.ChildCount; i++)
                if (group.GetChildAt(i) is { } child) ResetPressScales(child);
    }

    private static void ResetPress(View view)
    {
        view.Animate()?.Cancel();
        view.ScaleX = view.ScaleY = 1f;
    }

    public static void BounceSelection(View view)
    {
        if (!SystemEnabled) return;
        view.ScaleX = view.ScaleY = .94f;
        AnimateScale(view, 1f, 160);
    }
    public static void AnimateScale(View view, float scale, long durationMs)
    {
        var motion = view.Animate()!;
        motion.Cancel();
        motion.ScaleX(scale)!.ScaleY(scale)!.SetStartDelay(0)!.SetDuration(durationMs)!
            .SetInterpolator(EmphasizedDecelerate)!.Start();
    }

    public static void Reset(View view)
    {
        view.Animate()?.Cancel();
        view.Alpha = view.ScaleX = view.ScaleY = 1f;
        view.TranslationX = view.TranslationY = 0f;
    }

    public static void Enter(View view, float alpha, float scale, float x, float y, long durationMs, long delayMs = 0)
    {
        var motion = view.Animate()!;
        motion.Cancel();
        view.Alpha = alpha;
        view.ScaleX = view.ScaleY = scale;
        view.TranslationX = x;
        view.TranslationY = y;
        motion.Alpha(1f)!.ScaleX(1f)!.ScaleY(1f)!.TranslationX(0f)!.TranslationY(0f)!
            .SetStartDelay(delayMs)!.SetDuration(durationMs)!.SetInterpolator(EmphasizedDecelerate)!.Start();
    }

    public static void AnimateLyricTextIn(TextView view, float translateDp, float startAlpha, long durationMs, long delayMs = 0)
    {
        if (!SystemEnabled)
        {
            Reset(view);
            return;
        }
        Enter(view, startAlpha, 1f, 0f, translateDp * view.Resources!.DisplayMetrics!.Density, durationMs, delayMs);
    }

    public static void AnimateProgress(ProgressBar bar, int target, bool snap, ref ValueAnimator? animator,
        long durationMs = 210, Action<ValueAnimator>? completed = null)
    {
        if (snap || !SystemEnabled || !bar.IsShown)
        {
            Cancel(ref animator);
            if (bar.Progress != target) bar.Progress = target;
            return;
        }
        if (animator is not null && animator.IsRunning &&
            ProgressTargets.TryGetValue(animator, out var activeTarget) && activeTarget.Value == target) return;
        if (animator is null && bar.Progress == target) return;
        Cancel(ref animator);
        int current = bar.Progress;
        if (target <= current || target - current > bar.Max * .08)
        {
            bar.Progress = target;
            return;
        }
        var motion = animator = ValueAnimator.OfInt(current, target)!;
        ProgressTargets.AddOrUpdate(motion, new StrongBox<int>(target));
        motion.SetInterpolator(Linear);
        motion.SetDuration(durationMs);
        motion.Update += (_, _) => bar.Progress = ((Java.Lang.Integer)motion.AnimatedValue!).IntValue();
        Start(motion, completed);
    }

    // Smooth native property animation up to the next displayed second, rather
    // than invoking a managed update handler 5 times per second plus every frame.
    public static void AnimateTimelineProgress(ProgressBar bar, double? position, double? duration, double rate,
        long? nextDelay, bool snap, ref ValueAnimator? animator, Action<ValueAnimator>? completed = null, bool allowMotion = true)
    {
        int actual = LumaLyrics.Infrastructure.AndroidPresentationTiming.ProgressValue(position, duration, bar.Max);
        int target = nextDelay is long wait && position is double start
            ? LumaLyrics.Infrastructure.AndroidPresentationTiming.ProgressValue(start + wait * rate, duration, bar.Max) : actual;
        bool animate = allowMotion && SystemEnabled && bar.IsShown && nextDelay is > 0 && target > actual;
        if (!animate)
        {
            Cancel(ref animator);
            if (bar.Progress != actual) bar.Progress = actual;
            return;
        }
        // Correct a seek/drift immediately; normal rounding differences stay smooth.
        if (snap || Math.Abs(bar.Progress - actual) > 1)
        {
            Cancel(ref animator);
            bar.Progress = actual;
        }
        if (animator is not null && animator.IsRunning &&
            ProgressTargets.TryGetValue(animator, out var existing) && existing.Value == target) return;
        Cancel(ref animator);
        if (bar.Progress >= target) return;
        var motion = animator = ObjectAnimator.OfInt(bar, "progress", bar.Progress, target)!;
        ProgressTargets.AddOrUpdate(motion, new StrongBox<int>(target));
        motion.SetInterpolator(Linear);
        motion.SetDuration(Math.Max(1, nextDelay!.Value));
        Start(motion, completed);
    }

    public static void Start(ValueAnimator animator, Action<ValueAnimator>? completed)
    {
        animator.AnimationEnd += (_, _) =>
        {
            try { completed?.Invoke(animator); }
            finally
            {
                animator.RemoveAllUpdateListeners();
                animator.RemoveAllListeners();
                animator.Dispose();
            }
        };
        animator.Start();
    }

    public static void Cancel(ref ValueAnimator? animator)
    {
        var previous = animator;
        animator = null;
        // All owned animators dispose themselves on end, including cancellation.
        if (previous is not null && previous.Handle != IntPtr.Zero) previous.Cancel();
    }

    public static Bitmap? TryCopyBitmap(Bitmap? source)
    {
        try
        {
            return source is { IsRecycled: false } ? source.Copy(source.GetConfig() ?? Bitmap.Config.Argb8888!, false) : null;
        }
        catch (Exception e) when (e is ObjectDisposedException or Java.Lang.IllegalArgumentException
            or Java.Lang.IllegalStateException or Java.Lang.OutOfMemoryError)
        {
            return null;
        }
    }

    internal sealed class ArtworkFade(ImageView current, ImageView outgoing) : IDisposable
    {
        private Bitmap? snapshot, previous;
        private WeakReference<Bitmap>? source;
        private ValueAnimator? animator;

        public void Show(Bitmap? artwork, bool animate, long durationMs)
        {
            AndroidMotion.Cancel(ref animator);
            ClearOutgoing();
            // A motion reset or identical presentation keeps the owned immutable
            // snapshot. Never borrow/dispose the media source's active bitmap.
            if (!animate && artwork is not null && snapshot is not null &&
                source is not null && source.TryGetTarget(out var last) && ReferenceEquals(last, artwork))
            {
                current.Alpha = 1f;
                return;
            }
            source = artwork is null ? null : new(artwork);
            previous = snapshot;
            snapshot = AndroidMotion.TryCopyBitmap(artwork);
            current.SetImageBitmap(snapshot ?? artwork);
            current.Visibility = artwork is null ? ViewStates.Gone : ViewStates.Visible;
            current.Alpha = 1f;
            if (!animate || (previous is null && artwork is null))
            {
                ClearOutgoing();
                return;
            }

            if (previous is not null)
            {
                outgoing.SetImageBitmap(previous);
                outgoing.Alpha = 1f;
                outgoing.Visibility = ViewStates.Visible;
            }
            else
            {
                current.Alpha = 0f;
            }
            var motion = animator = ValueAnimator.OfFloat(0f, 1f)!;
            motion.SetDuration(durationMs);
            motion.SetInterpolator(EmphasizedDecelerate);
            motion.Update += (_, _) =>
            {
                if (previous is null) current.Alpha = motion.AnimatedFraction;
                else outgoing.Alpha = 1f - motion.AnimatedFraction;
            };
            Start(motion, ended =>
            {
                if (!ReferenceEquals(animator, ended)) return;
                animator = null;
                current.Alpha = 1f;
                ClearOutgoing();
            });
        }

        public void Dispose()
        {
            AndroidMotion.Cancel(ref animator);
            ClearOutgoing();
            current.Alpha = 1f;
            current.SetImageDrawable(null);
            snapshot?.Dispose();
            snapshot = null;
            source = null;
        }

        private void ClearOutgoing()
        {
            outgoing.SetImageDrawable(null);
            outgoing.Visibility = ViewStates.Gone;
            previous?.Dispose();
            previous = null;
        }
    }
}
