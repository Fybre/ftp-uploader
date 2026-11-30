using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace FtpUploader;

public partial class UserGuide : UserControl
{
    public UserGuide()
    {
        InitializeComponent();
        TopicsList.ItemsSource = UserGuideContent.Topics;
        TopicsList.SelectedIndex = 0;
    }
    void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (TopicsList == null) return;
        var query = SearchBox.Text.Trim();
        TopicsList.ItemsSource = UserGuideContent.Topics.Where(topic => query.Length == 0 ||
            (topic.Title + " " + topic.Introduction + " " + string.Join(" ", topic.Sections.Select(s => s.Heading + " " + string.Join(" ", s.Paragraphs))))
            .Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        TopicsList.SelectedIndex = TopicsList.Items.Count > 0 ? 0 : -1;
    }
    void TopicSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Reader == null) return;
        var document = new FlowDocument { FontFamily = new FontFamily("Segoe UI"), FontSize = 14, LineHeight = 23,
            PagePadding = new Thickness(20, 4, 24, 20), Foreground = new SolidColorBrush(Color.FromRgb(38, 54, 74)) };
        if (TopicsList.SelectedItem is GuideTopic topic)
        {
            document.Blocks.Add(new Paragraph(new Run(topic.Title)) { FontSize = 25, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
            document.Blocks.Add(new Paragraph(new Run(topic.Introduction)) { Margin = new Thickness(0, 0, 0, 16) });
            foreach (var section in topic.Sections)
            {
                document.Blocks.Add(new Paragraph(new Run(section.Heading)) { FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 6) });
                foreach (var text in section.Paragraphs) document.Blocks.Add(new Paragraph(new Run(text)) { Margin = new Thickness(0, 0, 0, 10) });
            }
        }
        else document.Blocks.Add(new Paragraph(new Run("No matching topics. Try another search.")));
        Reader.Document = document;
    }
}
