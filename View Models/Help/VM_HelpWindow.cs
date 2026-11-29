using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NPC_Plugin_Chooser_2.View_Models.Help;

/// <summary>A picture ready to show: the loaded image, its caption, and the labels shown above its
/// columns and left of its rows (empty when the picture has none).</summary>
public sealed record HelpPictureView(ImageSource Image, double PixelWidth, string Caption,
    IReadOnlyList<string> ColumnLabels, IReadOnlyList<string> RowLabels)
{
    public int ColumnCount => Math.Max(1, ColumnLabels.Count);
    public int RowCount => Math.Max(1, RowLabels.Count);
    public bool HasColumnLabels => ColumnLabels.Count > 0;
    public bool HasRowLabels => RowLabels.Count > 0;
}

/// <summary>Backs <c>Views.HelpWindow</c>: one topic, parsed and with its pictures loaded.</summary>
public sealed class VM_HelpWindow
{
    /// <summary>The folder beside the exe that holds the help pictures.</summary>
    public static string PictureFolder => Path.Combine(AppContext.BaseDirectory, "Help");

    public VM_HelpWindow(HelpTopic topic, string? pictureFolder = null)
    {
        Topic = topic;
        Paragraphs = HelpMarkup.Parse(topic.Text);
        Pictures = LoadPictures(topic.Pictures, pictureFolder ?? PictureFolder);
    }

    public HelpTopic Topic { get; }
    public string Title => Topic.Title;
    public IReadOnlyList<HelpParagraph> Paragraphs { get; }
    public IReadOnlyList<HelpPictureView> Pictures { get; }
    public bool HasPictures => Pictures.Count > 0;

    /// <summary>Loads each picture that exists. A missing or unreadable file is skipped, so the
    /// topic shows its text without it.</summary>
    private static IReadOnlyList<HelpPictureView> LoadPictures(IEnumerable<HelpPicture> pictures, string folder)
    {
        var loaded = new List<HelpPictureView>();
        foreach (var picture in pictures)
        {
            string path = Path.Combine(folder, picture.FileName);
            if (!File.Exists(path)) continue;
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad; // no file lock while the window is open
                image.UriSource = new Uri(path, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
                loaded.Add(new HelpPictureView(image, image.PixelWidth, picture.Caption,
                    picture.ColumnLabels ?? Array.Empty<string>(), picture.RowLabels ?? Array.Empty<string>()));
            }
            catch (Exception)
            {
                // A damaged file must not keep the help from opening.
            }
        }
        return loaded;
    }
}
