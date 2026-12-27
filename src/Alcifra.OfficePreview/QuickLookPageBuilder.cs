namespace Alcifra.OfficePreview;

/// <summary>
/// Flows laid-out elements onto fixed-size pages (ADR 1269 §3). Explicit page breaks and content overflowing the
/// bottom margin start a new page; past <see cref="QuickLookOptions.MaxPages"/> the builder stops and marks the
/// document truncated.
/// </summary>
internal sealed class QuickLookPageBuilder
{
    private readonly List<QuickLookPage> _pages = [];
    private readonly List<QuickLookElement> _elements = [];
    private readonly QuickLookOptions _options;
    private readonly List<QuickLookElement> _pageExtras = [];

    public QuickLookPageBuilder(double width, double height, QuickLookOptions options,
        double left = 56.7, double right = 56.7, double top = 56.7, double bottom = 56.7)
    {
        Width = width;
        Height = height;
        _options = options;
        MarginLeft = left;
        MarginRight = right;
        MarginTop = top;
        MarginBottom = bottom;
        CursorY = top;
    }

    public double Width { get; }
    public double Height { get; }
    public double MarginLeft { get; }
    public double MarginRight { get; }
    public double MarginTop { get; }
    public double MarginBottom { get; }
    public double ContentWidth => Math.Max(1, Width - MarginLeft - MarginRight);
    public double ContentBottom => Height - MarginBottom;
    public double CursorY { get; set; }
    public bool Truncated { get; private set; }

    /// <summary>Elements drawn on every page (headers/footers), added to each page when it is flushed.</summary>
    public void AddPageExtra(QuickLookElement element) => _pageExtras.Add(element);

    /// <summary>Starts a new page when the next block would cross the bottom margin.</summary>
    public bool EnsureSpace(double height)
    {
        if (height <= 0)
        {
            return !Truncated;
        }

        if (_elements.Count > 0 && CursorY + height > ContentBottom + 0.01)
        {
            NewPage();
        }

        return !Truncated;
    }

    public bool NewPage()
    {
        FlushPage();
        CursorY = MarginTop;
        return !Truncated;
    }

    /// <summary>Adds an element to the page being built; false when the page cap was reached (truncated).</summary>
    public bool Add(QuickLookElement element)
    {
        if (_pages.Count >= _options.MaxPages)
        {
            Truncated = true;
            return false;
        }

        _elements.Add(element);
        return true;
    }

    public QuickLookDocument Build(string? title = null)
    {
        FlushPage();
        return new QuickLookDocument(_pages, Truncated, title);
    }

    private void FlushPage()
    {
        if (_elements.Count == 0 && _pages.Count > 0)
        {
            return;
        }

        if (_elements.Count == 0 && _pageExtras.Count == 0 && _pages.Count == 0)
        {
            // An entirely empty document still shows one blank page.
            if (_pages.Count < _options.MaxPages)
            {
                _pages.Add(new QuickLookPage(Width, Height, []));
            }

            return;
        }

        if (_pages.Count >= _options.MaxPages)
        {
            Truncated = true;
            _elements.Clear();
            return;
        }

        var pageElements = _pageExtras.Count == 0 ? _elements.ToList() : _pageExtras.Concat(_elements).ToList();
        _pages.Add(new QuickLookPage(Width, Height, pageElements));
        _elements.Clear();
    }
}
