using System.Collections.ObjectModel;

namespace LocalExile.Editor.App.ViewModels;

/// <summary>
/// Headless-testable ViewModel for the reusable authentic Path of Exile live tooltip card preview.
/// </summary>
public sealed class PoeTooltipViewModel : ViewModelBase
{
    private string _title = string.Empty;
    private string _subtitle = string.Empty;
    private string _rarity = "Passive";
    private string _flavorText = string.Empty;
    private string _footerNote = string.Empty;

    public ObservableCollection<string> StatLines { get; } = [];

    public string Title
    {
        get => _title;
        set
        {
            if (SetField(ref _title, value))
            {
                OnPropertyChanged(nameof(DisplayTitle));
            }
        }
    }

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? "(Unnamed)" : Title;

    public string Subtitle
    {
        get => _subtitle;
        set
        {
            if (SetField(ref _subtitle, value))
            {
                OnPropertyChanged(nameof(HasSubtitle));
            }
        }
    }

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);

    public string Rarity
    {
        get => _rarity;
        set
        {
            if (SetField(ref _rarity, value))
            {
                OnPropertyChanged(nameof(BorderHex));
                OnPropertyChanged(nameof(HeaderBgHex));
                OnPropertyChanged(nameof(TitleHex));
            }
        }
    }

    public string FlavorText
    {
        get => _flavorText;
        set
        {
            if (SetField(ref _flavorText, value))
            {
                OnPropertyChanged(nameof(HasFlavorText));
            }
        }
    }

    public bool HasFlavorText => !string.IsNullOrWhiteSpace(FlavorText);

    public string FooterNote
    {
        get => _footerNote;
        set
        {
            if (SetField(ref _footerNote, value))
            {
                OnPropertyChanged(nameof(HasFooterNote));
            }
        }
    }

    public bool HasFooterNote => !string.IsNullOrWhiteSpace(FooterNote);
    public bool HasStatLines => StatLines.Count > 0;
    public bool HasNoStatLines => StatLines.Count == 0;

    /// <summary>Authentic PoE rarity frame border hex color.</summary>
    public string BorderHex => Rarity.ToLowerInvariant() switch
    {
        "unique" => "#AF6025",
        "rare" or "keystone" => "#D4A017",
        "notable" => "#C8A253",
        "magic" or "mod" => "#6C7BFF",
        "gem" or "jewelsocket" or "jewel" => "#1BA29B",
        "mastery" => "#8B5CF6",
        "normal" or "baseitem" => "#8A8A8A",
        _ => "#5B6472",
    };

    /// <summary>Authentic PoE dark tinted header background hex color.</summary>
    public string HeaderBgHex => Rarity.ToLowerInvariant() switch
    {
        "unique" => "#2B180B",
        "rare" or "keystone" => "#2A220B",
        "notable" => "#251E10",
        "magic" or "mod" => "#141933",
        "gem" or "jewelsocket" or "jewel" => "#0D2426",
        "mastery" => "#1F1633",
        "normal" or "baseitem" => "#1C1F26",
        _ => "#191D24",
    };

    /// <summary>Authentic PoE rarity title text hex color (high contrast on HeaderBgHex).</summary>
    public string TitleHex => Rarity.ToLowerInvariant() switch
    {
        "unique" => "#F49B54",
        "rare" or "keystone" => "#FFE885",
        "notable" => "#F5D78E",
        "magic" or "mod" => "#9CB3FF",
        "gem" or "jewelsocket" or "jewel" => "#5EEAD4",
        "mastery" => "#D2A8FF",
        "normal" or "baseitem" => "#E6EDF3",
        _ => "#E6EDF3",
    };

    public void Update(
        string title,
        string subtitle,
        string rarity,
        IEnumerable<string> statLines,
        string? flavorText = null,
        string? footerNote = null)
    {
        Title = title;
        Subtitle = subtitle;
        Rarity = rarity;
        FlavorText = flavorText ?? string.Empty;
        FooterNote = footerNote ?? string.Empty;

        StatLines.Clear();
        foreach (string line in statLines)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                StatLines.Add(line);
            }
        }

        OnPropertyChanged(nameof(HasStatLines));
        OnPropertyChanged(nameof(HasNoStatLines));
    }

    public void Clear()
    {
        Title = string.Empty;
        Subtitle = string.Empty;
        Rarity = "Passive";
        FlavorText = string.Empty;
        FooterNote = string.Empty;
        StatLines.Clear();
        OnPropertyChanged(nameof(HasStatLines));
        OnPropertyChanged(nameof(HasNoStatLines));
    }
}
