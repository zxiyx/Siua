using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Siua.Common;

namespace Siua.Controls;

/// <summary>Travelto 风格的轻量 Markdown 渲染控件，支持亮暗主题自动切换。</summary>
public sealed class TuiMarkdownView : UserControl
{
    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<TuiMarkdownView, string?>(nameof(Markdown));

    public static readonly StyledProperty<bool> IsCompactProperty =
        AvaloniaProperty.Register<TuiMarkdownView, bool>(nameof(IsCompact));

    static TuiMarkdownView()
    {
        MarkdownProperty.Changed.AddClassHandler<TuiMarkdownView>((view, _) => view.Rebuild());
        IsCompactProperty.Changed.AddClassHandler<TuiMarkdownView>((view, _) => view.Rebuild());
    }

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public bool IsCompact
    {
        get => GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    public TuiMarkdownView()
    {
        Rebuild();
    }

    private void Rebuild()
    {
        IReadOnlyList<MarkdownBlock> blocks = MarkdownDocumentParser.Parse(Markdown);
        if (blocks.Count == 0)
        {
            Content = null;
            return;
        }

        var root = new StackPanel
        {
            Spacing = IsCompact ? 8 : 11
        };

        for (int i = 0; i < blocks.Count; i++)
        {
            root.Children.Add(RenderBlock(blocks[i], isFirst: i == 0));
        }

        Content = root;
    }

    private Control RenderBlock(MarkdownBlock block, bool isFirst)
    {
        return block switch
        {
            MarkdownHeadingBlock heading => RenderHeading(heading, isFirst),
            MarkdownParagraphBlock paragraph => RenderParagraph(paragraph),
            MarkdownListBlock list => RenderList(list),
            MarkdownCodeBlock code => RenderCodeBlock(code),
            MarkdownQuoteBlock quote => RenderQuoteBlock(quote),
            MarkdownDividerBlock => RenderDivider(),
            MarkdownTableBlock table => RenderTable(table),
            _ => new Border()
        };
    }

    private Control RenderHeading(MarkdownHeadingBlock heading, bool isFirst)
    {
        double fontSize = (heading.Level, IsCompact) switch
        {
            (1, true) => 15.0,
            (1, false) => 18.0,
            (2, true) => 13.5,
            (2, false) => 15.5,
            (3, true) => 13.0,
            (3, false) => 14.0,
            (_, true) => 12.5,
            (_, false) => 13.0
        };

        var tb = new SelectableTextBlock
        {
            FontSize = fontSize,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = isFirst ? default : new Thickness(0, IsCompact ? 4 : 6, 0, 0)
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TuiText");
        AppendInlines(tb.Inlines, heading.Inlines, fontSize, isHeading: true);
        return tb;
    }

    private Control RenderParagraph(MarkdownParagraphBlock paragraph)
    {
        double fontSize = IsCompact ? 12.5 : 13.0;
        var tb = new SelectableTextBlock
        {
            FontSize = fontSize,
            LineHeight = IsCompact ? 19.0 : 21.0,
            TextWrapping = TextWrapping.Wrap
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TuiMuted");
        AppendInlines(tb.Inlines, paragraph.Inlines, fontSize);
        return tb;
    }

    private Control RenderList(MarkdownListBlock list)
    {
        double fontSize = IsCompact ? 12.5 : 13.0;
        double lineHeight = IsCompact ? 19.0 : 21.0;

        var container = new StackPanel
        {
            Spacing = IsCompact ? 4 : 6
        };

        foreach (MarkdownListItem item in list.Items)
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 8,
                Margin = new Thickness(item.IndentLevel * 16, 0, 0, 0)
            };

            string markerText;
            string markerBrushKey = "TuiSubtle";
            if (item.IsChecked is bool checkedState)
            {
                markerText = checkedState ? "☑" : "☐";
                markerBrushKey = checkedState ? "TuiSuccess" : "TuiSubtle";
            }
            else if (list.IsOrdered)
            {
                markerText = item.Marker;
            }
            else
            {
                markerText = item.IndentLevel > 0 ? "◦" : "•";
            }

            var marker = new TextBlock
            {
                Text = markerText,
                FontSize = fontSize,
                LineHeight = lineHeight,
                FontWeight = list.IsOrdered ? FontWeight.Medium : FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Top,
                MinWidth = list.IsOrdered ? 18 : 10
            };
            marker[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(markerBrushKey);

            var content = new SelectableTextBlock
            {
                FontSize = fontSize,
                LineHeight = lineHeight,
                TextWrapping = TextWrapping.Wrap
            };
            content[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TuiMuted");
            AppendInlines(content.Inlines, item.Inlines, fontSize);

            Grid.SetColumn(content, 1);
            row.Children.Add(marker);
            row.Children.Add(content);
            container.Children.Add(row);
        }

        return container;
    }

    private Control RenderCodeBlock(MarkdownCodeBlock code)
    {
        var codeText = new SelectableTextBlock
        {
            Text = code.Code,
            FontSize = 12.0,
            LineHeight = 18.0
        };
        if (TryResolveFontFamily("MonoFont", out FontFamily? mono) && mono is not null)
            codeText.FontFamily = mono;
        codeText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TuiText");

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = codeText
        };

        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10),
            Child = scroll
        };
        border[!Border.BackgroundProperty] = new DynamicResourceExtension("TuiSunken");
        border[!Border.BorderBrushProperty] = new DynamicResourceExtension("TuiLine");
        return border;
    }

    private Control RenderQuoteBlock(MarkdownQuoteBlock quote)
    {
        var inner = new StackPanel
        {
            Spacing = IsCompact ? 6 : 8
        };
        for (int i = 0; i < quote.Blocks.Count; i++)
            inner.Children.Add(RenderBlock(quote.Blocks[i], isFirst: i == 0));

        var border = new Border
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(0, 6, 6, 0),
            Padding = new Thickness(12, 8),
            Child = inner
        };
        border[!Border.BorderBrushProperty] = new DynamicResourceExtension("TuiBorderStrong");
        border[!Border.BackgroundProperty] = new DynamicResourceExtension("TuiFill");
        return border;
    }

    private Control RenderDivider()
    {
        var divider = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 4)
        };
        divider[!Border.BackgroundProperty] = new DynamicResourceExtension("TuiLine");
        return divider;
    }

    private Control RenderTable(MarkdownTableBlock table)
    {
        int colCount = table.Headers.Count;
        var grid = new Grid();
        for (int c = 0; c < colCount; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

        // Header row + divider + data rows
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        double fontSize = IsCompact ? 12.0 : 12.5;

        var headerBg = new Border();
        headerBg[!Border.BackgroundProperty] = new DynamicResourceExtension("TuiFill");
        Grid.SetRow(headerBg, 0);
        Grid.SetColumnSpan(headerBg, colCount);
        grid.Children.Add(headerBg);

        for (int c = 0; c < colCount; c++)
        {
            var tb = new SelectableTextBlock
            {
                FontSize = fontSize,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(10, 7)
            };
            tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TuiText");
            AppendInlines(tb.Inlines, table.Headers[c], fontSize);
            Grid.SetRow(tb, 0);
            Grid.SetColumn(tb, c);
            grid.Children.Add(tb);
        }

        int rowIndex = 1;
        foreach (IReadOnlyList<IReadOnlyList<MarkdownInline>> row in table.Rows)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var divider = new Border { Height = 1 };
            divider[!Border.BackgroundProperty] = new DynamicResourceExtension("TuiLine");
            Grid.SetRow(divider, rowIndex);
            Grid.SetColumnSpan(divider, colCount);
            grid.Children.Add(divider);
            rowIndex++;

            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (int c = 0; c < colCount; c++)
            {
                var cell = new SelectableTextBlock
                {
                    FontSize = fontSize,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(10, 7)
                };
                cell[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TuiMuted");
                if (c < row.Count)
                    AppendInlines(cell.Inlines, row[c], fontSize);
                Grid.SetRow(cell, rowIndex);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
            rowIndex++;
        }

        var container = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = grid
        };
        container[!Border.BorderBrushProperty] = new DynamicResourceExtension("TuiLine");
        return container;
    }

    private void AppendInlines(
        InlineCollection? target,
        IReadOnlyList<MarkdownInline> inlines,
        double baseFontSize,
        bool isHeading = false,
        bool isBold = false,
        bool isItalic = false,
        bool isStrike = false)
    {
        if (target is null)
            return;

        foreach (MarkdownInline inline in inlines)
        {
            switch (inline)
            {
                case MarkdownTextInline text:
                {
                    var run = new Run(text.Text);
                    if (isBold)
                    {
                        run.FontWeight = FontWeight.SemiBold;
                        if (!isHeading)
                            run[!TextElement.ForegroundProperty] = new DynamicResourceExtension("TuiText");
                    }
                    if (isItalic)
                        run.FontStyle = FontStyle.Italic;
                    if (isStrike)
                        run.TextDecorations = TextDecorations.Strikethrough;
                    target.Add(run);
                    break;
                }
                case MarkdownBoldInline bold:
                    AppendInlines(target, bold.Children, baseFontSize, isHeading, isBold: true, isItalic, isStrike);
                    break;
                case MarkdownItalicInline italic:
                    AppendInlines(target, italic.Children, baseFontSize, isHeading, isBold, isItalic: true, isStrike);
                    break;
                case MarkdownStrikethroughInline strike:
                    AppendInlines(target, strike.Children, baseFontSize, isHeading, isBold, isItalic, isStrike: true);
                    break;
                case MarkdownCodeInline code:
                {
                    var run = new Run($" {code.Code} ")
                    {
                        FontSize = Math.Max(11.0, baseFontSize - 0.5)
                    };
                    if (TryResolveFontFamily("MonoFont", out FontFamily? mono) && mono is not null)
                        run.FontFamily = mono;
                    run[!Inline.BackgroundProperty] = new DynamicResourceExtension("TuiFill");
                    run[!TextElement.ForegroundProperty] = new DynamicResourceExtension("TuiText");
                    if (isStrike)
                        run.TextDecorations = TextDecorations.Strikethrough;
                    target.Add(run);
                    break;
                }
                case MarkdownLinkInline link:
                {
                    var labelText = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(link.Label) ? link.Url : link.Label,
                        FontSize = baseFontSize,
                        TextWrapping = TextWrapping.Wrap
                    };
                    if (isBold)
                        labelText.FontWeight = FontWeight.SemiBold;
                    if (isItalic)
                        labelText.FontStyle = FontStyle.Italic;

                    var btn = new Button
                    {
                        Content = labelText
                    };
                    btn.Classes.Add("tui-md-link");
                    ToolTip.SetTip(btn, link.Url);
                    string targetUrl = link.Url;
                    btn.Click += (_, _) => OpenSafeExternalUrl(targetUrl);

                    target.Add(new InlineUIContainer(btn)
                    {
                        BaselineAlignment = BaselineAlignment.TextBottom
                    });
                    break;
                }
                case MarkdownLineBreakInline:
                    target.Add(new LineBreak());
                    break;
            }
        }
    }

    private static bool TryResolveFontFamily(string resourceKey, out FontFamily? fontFamily)
    {
        if (Application.Current is { } app && app.TryFindResource(resourceKey, out object? res) && res is FontFamily ff)
        {
            fontFamily = ff;
            return true;
        }
        fontFamily = null;
        return false;
    }

    private static void OpenSafeExternalUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri))
            return;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Ignore browser launch failures on release links.
        }
    }
}
