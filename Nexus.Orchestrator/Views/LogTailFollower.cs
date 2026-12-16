using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Nexus.Orchestrator.Views;

/// <summary>
/// Keeps one log ListView pinned to its newest line while it is following. This is the shared
/// tailing behaviour for every terminal surface (Combined, Split, Services cards, service
/// detail and compact consoles): new lines scroll into view immediately, and follow pauses
/// only when the user scrolls back, resuming as soon as they return to the bottom.
/// </summary>
internal sealed class LogTailFollower
{
    private const double FollowSlop = 24;
    private const double ExtentEpsilon = 0.5;
    private const int MaxPasses = 48;
    private const int RequiredSettlePasses = 3;

    private readonly ListView _list;
    private readonly Func<bool> _isFollowing;
    private readonly Action<bool> _setFollowing;

    private ScrollViewer? _scroll;
    private bool _scrollHooked;
    private bool _attached;
    private bool _tailPending;
    private bool _renderingHooked;
    private int _passes;
    private int _settlePasses;
    private double _lastScrollableHeight = double.NaN;
    private double _lastVerticalOffset = double.NaN;
    private double _lastTargetHeight = double.NaN;

    public LogTailFollower(ListView list, Func<bool> isFollowing, Action<bool> setFollowing)
    {
        _list = list;
        _isFollowing = isFollowing;
        _setFollowing = setFollowing;

        _list.Loaded += OnListLoaded;
        _list.Unloaded += OnListUnloaded;
        _list.LayoutUpdated += OnLayoutUpdated;
        _attached = true;

        EnsureScroll();
    }

    public ListView List => _list;

    public ScrollViewer? ScrollViewer
    {
        get
        {
            EnsureScroll();
            return _scroll;
        }
    }

    public void RequestTail()
    {
        if (!_attached || !_isFollowing())
        {
            return;
        }

        EnsureScroll();

        // Restart the pass counter: a steady stream of lines should never exhaust the budget
        // while it is still being scrolled to the bottom.
        _tailPending = true;
        _passes = 0;
        _settlePasses = 0;
        _lastTargetHeight = double.NaN;

        // LayoutUpdated covers the row-realization pass; Rendering keeps the follower alive if
        // layout has already run but the ScrollViewer extent settles a frame later.
        if (!_renderingHooked)
        {
            CompositionTarget.Rendering += OnRendering;
            _renderingHooked = true;
        }

        // If the content is already laid out (for example when the user clicks "Following" or
        // "Jump to latest"), apply a pass immediately instead of waiting for the next layout.
        if (_list.IsLoaded)
        {
            ApplyTailPass();
        }
    }

    public void FollowNow()
    {
        if (!_isFollowing())
        {
            _setFollowing(true);
        }

        RequestTail();
    }

    public void Detach()
    {
        if (!_attached)
        {
            return;
        }

        _attached = false;
        _list.Loaded -= OnListLoaded;
        _list.Unloaded -= OnListUnloaded;
        _list.LayoutUpdated -= OnLayoutUpdated;

        if (_scrollHooked && _scroll is not null)
        {
            _scroll.ViewChanged -= OnScrollViewChanged;
            _scrollHooked = false;
        }

        StopRendering();
        _tailPending = false;
    }

    private void OnListLoaded(object sender, RoutedEventArgs e)
    {
        EnsureScroll();
        RequestTail();
    }

    private void OnListUnloaded(object sender, RoutedEventArgs e)
    {
        // Keep the follower attached across card collapse/expand, but stop work while the list
        // is out of the visual tree. The next Loaded event re-arms it.
        StopRendering();
        _tailPending = false;
    }

    private void EnsureScroll()
    {
        if (_scroll is null)
        {
            _scroll = LogTextWrap.FindDescendant<ScrollViewer>(_list);
            if (_scroll is not null)
            {
                _lastScrollableHeight = _scroll.ScrollableHeight;
                _lastVerticalOffset = _scroll.VerticalOffset;
            }
        }

        if (_scroll is not null && !_scrollHooked)
        {
            _scroll.ViewChanged += OnScrollViewChanged;
            _scrollHooked = true;
        }
    }

    private void OnRendering(object? sender, object e) => ApplyTailPass();

    private void OnLayoutUpdated(object? sender, object e)
    {
        if (!_attached || !_list.IsLoaded)
        {
            return;
        }

        if (_tailPending)
        {
            ApplyTailPass();
            return;
        }

        if (!_isFollowing())
        {
            return;
        }

        EnsureScroll();
        if (_scroll is null || _list.Items.Count == 0)
        {
            return;
        }

        // A virtualized ListView changes its extent as containers are realized (and the
        // ScrollViewer can grow when the window resizes or wrap toggles). If we are following
        // and content now extends below the viewport, re-arm the tail instead of silently
        // staying behind until the next log line arrives.
        var target = _scroll.ScrollableHeight;
        var extentChanged = double.IsNaN(_lastScrollableHeight) ||
                            Math.Abs(target - _lastScrollableHeight) > ExtentEpsilon;
        if (extentChanged && target > _scroll.VerticalOffset + ExtentEpsilon)
        {
            RequestTail();
        }
    }

    private void ApplyTailPass()
    {
        if (!_attached || !_tailPending)
        {
            StopRendering();
            return;
        }

        if (!_isFollowing() || !_list.IsLoaded)
        {
            FinishTail();
            return;
        }

        EnsureScroll();
        if (_scroll is null || _list.Items.Count == 0)
        {
            FinishTail();
            return;
        }

        var target = _scroll.ScrollableHeight;
        var offset = _scroll.VerticalOffset;

        if (double.IsNaN(_lastTargetHeight) || Math.Abs(target - _lastTargetHeight) > ExtentEpsilon)
        {
            // The extent changed (new rows were laid out or wrapped rows re-measured): restart
            // the settled-pass count so we do not release the tail while it is still moving.
            _lastTargetHeight = target;
            _settlePasses = 0;
        }

        var atEnd = target <= 0 || offset >= target - ExtentEpsilon;

        if (!atEnd)
        {
            // Jump straight to the true bottom instead of ScrollIntoView, which stops at the
            // top edge of a wrapped row and leaves its last lines below the viewport.
            _scroll.ChangeView(null, target, null, true);
            _settlePasses = 0;
        }
        else
        {
            _settlePasses++;
        }

        _passes++;

        // Virtualized and wrapped rows can change ScrollableHeight after the newest row is
        // realized, so stay armed for a few settled frames before releasing.
        if ((atEnd && _settlePasses >= RequiredSettlePasses) || _passes >= MaxPasses)
        {
            FinishTail();
        }
    }

    private void FinishTail()
    {
        _tailPending = false;
        _passes = 0;
        _settlePasses = 0;
        _lastTargetHeight = double.NaN;
        _lastScrollableHeight = _scroll?.ScrollableHeight ?? double.NaN;
        _lastVerticalOffset = _scroll?.VerticalOffset ?? double.NaN;
        StopRendering();
    }

    private void StopRendering()
    {
        if (_renderingHooked)
        {
            CompositionTarget.Rendering -= OnRendering;
            _renderingHooked = false;
        }
    }

    private void OnScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_scroll is null)
        {
            return;
        }

        var height = _scroll.ScrollableHeight;
        var offset = _scroll.VerticalOffset;

        // Programmatic tail scrolling, or layout caused by new/trimmed rows, must never be
        // mistaken for the user reading back through history.
        if (_tailPending)
        {
            _lastScrollableHeight = height;
            _lastVerticalOffset = offset;
            return;
        }

        var heightChanged = !double.IsNaN(_lastScrollableHeight) &&
                            Math.Abs(height - _lastScrollableHeight) > ExtentEpsilon;
        var offsetChanged = !double.IsNaN(_lastVerticalOffset) &&
                            Math.Abs(offset - _lastVerticalOffset) > 0.5;
        _lastScrollableHeight = height;
        _lastVerticalOffset = offset;

        var nearEnd = offset >= height - FollowSlop;

        if (offsetChanged)
        {
            // The viewport moved without our tailing driving it. Virtualization can also
            // change the extent in the same event, so judge follow from the offset itself
            // rather than discarding the event when the height differs.
            if (_isFollowing())
            {
                if (!nearEnd)
                {
                    _setFollowing(false);
                }
            }
            else if (nearEnd)
            {
                _setFollowing(true);
                RequestTail();
            }

            return;
        }

        if (heightChanged)
        {
            // The extent changed while the viewport stayed put (rows realized/re-measured or
            // the viewport resized). Never treat that as the user scrolling back, but if we
            // are following and content now extends below the viewport, chase the tail.
            if (_isFollowing() && height > offset + ExtentEpsilon)
            {
                RequestTail();
            }

            return;
        }

        if (!_isFollowing())
        {
            if (nearEnd)
            {
                _setFollowing(true);
                RequestTail();
            }
        }
    }
}
