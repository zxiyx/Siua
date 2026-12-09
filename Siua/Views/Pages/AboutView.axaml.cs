using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Siua.ViewModels;

namespace Siua.Views.Pages;

/// <summary>展示应用版本、平滑形变卡片与 GitHub Release 更新说明的关于页面。</summary>
public partial class AboutView : UserControl
{
    private static readonly TimeSpan MorphDuration = TimeSpan.FromMilliseconds(420);
    private static readonly TimeSpan FadeOutDuration = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan FadeInDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan FadeInDelay = TimeSpan.FromMilliseconds(110);
    private static readonly TimeSpan PanelEnterDuration = TimeSpan.FromMilliseconds(380);
    private static readonly TimeSpan PanelEnterDelay = TimeSpan.FromMilliseconds(95);
    private static readonly TimeSpan PanelExitDuration = TimeSpan.FromMilliseconds(180);

    private AboutViewModel? _boundVm;
    private CancellationTokenSource? _animationCts;
    private bool _isAttached;
    private bool _isLayoutInitialized;
    private bool _currentExpanded;

    public AboutView()
    {
        InitializeComponent();
        StageHost.PropertyChanged += OnStageGeometryChanged;
        PageScrollViewer.PropertyChanged += OnStageGeometryChanged;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        UnsubscribeViewModel();

        if (DataContext is AboutViewModel vm)
        {
            _boundVm = vm;
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
        }

        if (_isAttached)
            SyncInitialState();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        _isLayoutInitialized = false;
        SyncInitialState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        CancelPendingAnimations();
        base.OnDetachedFromVisualTree(e);
    }

    private void UnsubscribeViewModel()
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isAttached || _boundVm is null)
            return;

        if (e.PropertyName == nameof(AboutViewModel.HasAvailableUpdate))
        {
            if (_boundVm.HasAvailableUpdate)
                _boundVm.HasPlayedInitialReveal = true;
            ApplyState(_boundVm.HasAvailableUpdate, animate: true);
        }
        else if (e.PropertyName is nameof(AboutViewModel.UpdateStatusText) or nameof(AboutViewModel.HasUpdateStatusText))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_isAttached)
                    SnapCurrentGeometry();
            }, DispatcherPriority.Loaded);
        }
    }

    private void OnStageGeometryChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (!_isAttached)
            return;

        if (e.Property == BoundsProperty || e.Property == ScrollViewer.ViewportProperty)
        {
            if (!_isLayoutInitialized && StageHost.Bounds.Width > 0)
            {
                _isLayoutInitialized = true;
                SyncInitialState();
            }
            else if (_isLayoutInitialized)
            {
                SnapCurrentGeometry();
            }
        }
    }

    private void SyncInitialState()
    {
        CancelPendingAnimations();
        if (_boundVm is null)
            return;

        bool hasUpdate = _boundVm.HasAvailableUpdate;
        if (!hasUpdate)
        {
            ApplyState(expanded: false, animate: false);
            return;
        }

        if (!_boundVm.HasPlayedInitialReveal && StageHost.Bounds.Width > 0)
        {
            _boundVm.HasPlayedInitialReveal = true;
            ApplyState(expanded: false, animate: false);

            var cts = new CancellationTokenSource();
            _animationCts = cts;
            _ = TriggerInitialRevealAsync(cts.Token);
        }
        else
        {
            ApplyState(expanded: true, animate: false);
        }
    }

    private async Task TriggerInitialRevealAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(55, token);
            if (!token.IsCancellationRequested && _isAttached && _boundVm?.HasAvailableUpdate == true)
                ApplyState(expanded: true, animate: true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelPendingAnimations()
    {
        _animationCts?.Cancel();
        _animationCts?.Dispose();
        _animationCts = null;
    }

    private void SnapCurrentGeometry()
    {
        if (StageHost.Bounds.Width <= 0)
            return;

        DisableAllTransitions();
        var (stageWidth, stageHeight, squareSize, wideHeight, centerX, centerY) = MeasureStageMetrics();
        StageHost.MinHeight = Math.Max(squareSize, stageHeight);

        SquareHeroContent.Width = Math.Max(0, squareSize - 2);
        WideHeroContent.Width = Math.Max(0, stageWidth - 2);

        if (_currentExpanded)
        {
            HeroCard.Width = stageWidth;
            HeroCard.Height = wideHeight;
            HeroCard.CornerRadius = new CornerRadius(16);
            HeroCard.RenderTransform = TransformOperations.Parse("translate(0px, 0px)");
            ReleaseNotesPanel.Margin = new Thickness(0, wideHeight + 16, 0, 0);
        }
        else
        {
            HeroCard.Width = squareSize;
            HeroCard.Height = squareSize;
            HeroCard.CornerRadius = new CornerRadius(20);
            HeroCard.RenderTransform = TransformOperations.Parse($"translate({centerX:F1}px, {centerY:F1}px)");
        }
    }

    private void ApplyState(bool expanded, bool animate)
    {
        CancelPendingAnimations();
        _currentExpanded = expanded;

        var (stageWidth, stageHeight, squareSize, wideHeight, centerX, centerY) = MeasureStageMetrics();
        StageHost.MinHeight = Math.Max(squareSize, stageHeight);

        SquareHeroContent.Width = Math.Max(0, squareSize - 2);
        WideHeroContent.Width = Math.Max(0, stageWidth - 2);

        if (double.IsNaN(HeroCard.Width) || HeroCard.Width <= 0 || double.IsNaN(HeroCard.Height) || HeroCard.Height <= 0)
            animate = false;

        if (!animate)
        {
            DisableAllTransitions();

            HeroCard.Width = expanded ? stageWidth : squareSize;
            HeroCard.Height = expanded ? wideHeight : squareSize;
            HeroCard.CornerRadius = new CornerRadius(expanded ? 16 : 20);
            HeroCard.RenderTransform = expanded
                ? TransformOperations.Parse("translate(0px, 0px)")
                : TransformOperations.Parse($"translate({centerX:F1}px, {centerY:F1}px)");

            SquareHeroContent.Opacity = expanded ? 0 : 1;
            SquareHeroContent.IsHitTestVisible = !expanded;
            SquareHeroContent.RenderTransform = TransformOperations.Parse(expanded ? "scale(0.96)" : "scale(1)");

            WideHeroContent.Opacity = expanded ? 1 : 0;
            WideHeroContent.IsHitTestVisible = expanded;
            WideHeroContent.RenderTransform = TransformOperations.Parse(expanded ? "scale(1)" : "scale(0.96)");

            ReleaseNotesPanel.Margin = new Thickness(0, wideHeight + 16, 0, 0);
            ReleaseNotesPanel.Opacity = expanded ? 1 : 0;
            ReleaseNotesPanel.RenderTransform = TransformOperations.Parse("translateY(0px) scale(1)");
            ReleaseNotesPanel.IsVisible = expanded;
            return;
        }

        var ease = new SplineEasing(0.22, 1.0, 0.36, 1.0);
        var exitEase = new SplineEasing(0.4, 0.0, 1.0, 1.0);

        HeroCard.Transitions =
        [
            new DoubleTransition { Property = WidthProperty, Duration = MorphDuration, Easing = ease },
            new DoubleTransition { Property = HeightProperty, Duration = MorphDuration, Easing = ease },
            new TransformOperationsTransition { Property = RenderTransformProperty, Duration = MorphDuration, Easing = ease },
            new CornerRadiusTransition { Property = Border.CornerRadiusProperty, Duration = MorphDuration, Easing = ease }
        ];

        SquareHeroContent.Transitions =
        [
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = expanded ? FadeOutDuration : FadeInDuration,
                Delay = expanded ? TimeSpan.Zero : FadeInDelay,
                Easing = expanded ? exitEase : ease
            },
            new TransformOperationsTransition
            {
                Property = RenderTransformProperty,
                Duration = expanded ? FadeOutDuration : FadeInDuration,
                Delay = expanded ? TimeSpan.Zero : FadeInDelay,
                Easing = ease
            }
        ];

        WideHeroContent.Transitions =
        [
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = expanded ? FadeInDuration : FadeOutDuration,
                Delay = expanded ? FadeInDelay : TimeSpan.Zero,
                Easing = expanded ? ease : exitEase
            },
            new TransformOperationsTransition
            {
                Property = RenderTransformProperty,
                Duration = expanded ? FadeInDuration : FadeOutDuration,
                Delay = expanded ? FadeInDelay : TimeSpan.Zero,
                Easing = ease
            }
        ];

        HeroCard.Width = expanded ? stageWidth : squareSize;
        HeroCard.Height = expanded ? wideHeight : squareSize;
        HeroCard.CornerRadius = new CornerRadius(expanded ? 16 : 20);
        HeroCard.RenderTransform = expanded
            ? TransformOperations.Parse("translate(0px, 0px)")
            : TransformOperations.Parse($"translate({centerX:F1}px, {centerY:F1}px)");

        SquareHeroContent.IsHitTestVisible = !expanded;
        SquareHeroContent.Opacity = expanded ? 0 : 1;
        SquareHeroContent.RenderTransform = TransformOperations.Parse(expanded ? "scale(0.96)" : "scale(1)");

        WideHeroContent.IsHitTestVisible = expanded;
        WideHeroContent.Opacity = expanded ? 1 : 0;
        WideHeroContent.RenderTransform = TransformOperations.Parse(expanded ? "scale(1)" : "scale(0.96)");

        if (expanded)
        {
            ReleaseNotesPanel.Transitions = null;
            ReleaseNotesPanel.Margin = new Thickness(0, wideHeight + 16, 0, 0);
            ReleaseNotesPanel.Opacity = 0;
            ReleaseNotesPanel.RenderTransform = TransformOperations.Parse("translateY(24px) scale(0.985)");
            ReleaseNotesPanel.IsVisible = true;

            var cts = new CancellationTokenSource();
            _animationCts = cts;
            Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested || !_isAttached || !_currentExpanded)
                    return;

                ReleaseNotesPanel.Transitions =
                [
                    new DoubleTransition
                    {
                        Property = OpacityProperty,
                        Duration = TimeSpan.FromMilliseconds(340),
                        Delay = TimeSpan.FromMilliseconds(110),
                        Easing = ease
                    },
                    new TransformOperationsTransition
                    {
                        Property = RenderTransformProperty,
                        Duration = PanelEnterDuration,
                        Delay = PanelEnterDelay,
                        Easing = ease
                    }
                ];

                ReleaseNotesPanel.Opacity = 1;
                ReleaseNotesPanel.RenderTransform = TransformOperations.Parse("translateY(0px) scale(1)");
            }, DispatcherPriority.Render);
        }
        else if (ReleaseNotesPanel.IsVisible)
        {
            PageScrollViewer.Offset = Vector.Zero;
            ReleaseNotesPanel.Transitions =
            [
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = PanelExitDuration,
                    Easing = exitEase
                },
                new TransformOperationsTransition
                {
                    Property = RenderTransformProperty,
                    Duration = PanelExitDuration,
                    Easing = exitEase
                }
            ];
            ReleaseNotesPanel.Opacity = 0;
            ReleaseNotesPanel.RenderTransform = TransformOperations.Parse("translateY(16px) scale(0.985)");

            var cts = new CancellationTokenSource();
            _animationCts = cts;
            _ = HideReleaseNotesAfterExitAsync(cts.Token);
        }
    }

    private async Task HideReleaseNotesAfterExitAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(200, token);
            if (!token.IsCancellationRequested && _isAttached && !_currentExpanded)
                ReleaseNotesPanel.IsVisible = false;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void DisableAllTransitions()
    {
        HeroCard.Transitions = null;
        SquareHeroContent.Transitions = null;
        WideHeroContent.Transitions = null;
        ReleaseNotesPanel.Transitions = null;
    }

    private (double StageWidth, double StageHeight, double SquareSize, double WideHeight, double CenterX, double CenterY) MeasureStageMetrics()
    {
        double stageWidth = StageHost.Bounds.Width > 10 ? StageHost.Bounds.Width : 900;
        double viewportHeight = PageScrollViewer.Viewport.Height > 10 ? PageScrollViewer.Viewport.Height : 600;
        double stageHeight = Math.Max(360, viewportHeight - 28);

        double squareSize = Math.Min(360, Math.Max(280, Math.Min(stageWidth, stageHeight)));

        double innerWideWidth = Math.Max(0, stageWidth - 2);
        WideHeroContent.Width = innerWideWidth;
        WideHeroContent.Measure(new Size(innerWideWidth, double.PositiveInfinity));
        double wideHeight = Math.Max(148, Math.Ceiling(WideHeroContent.DesiredSize.Height) + 2);

        double centerX = Math.Max(0, Math.Round((stageWidth - squareSize) / 2.0));
        double centerY = Math.Max(0, Math.Round((stageHeight - squareSize) / 2.0));
        return (stageWidth, stageHeight, squareSize, wideHeight, centerX, centerY);
    }
}
