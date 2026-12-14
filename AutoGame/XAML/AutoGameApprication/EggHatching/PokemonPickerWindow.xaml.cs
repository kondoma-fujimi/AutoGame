using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AutoGameApprication.PokemonData;

namespace AutoGameApprication.EggHatching
{
    /// <summary>ドット絵の一覧からポケモンを選ぶ画面。</summary>
    public partial class PokemonPickerWindow : Window
    {
        private readonly IReadOnlyList<PokemonEntry> _candidates;
        private readonly CancellationTokenSource _cancellation = new();

        public PokemonEntry? SelectedPokemon { get; private set; }

        public PokemonPickerWindow(IReadOnlyList<PokemonEntry> candidates, PokemonEntry? current, string gameTitle)
        {
            _candidates = candidates;
            InitializeComponent();
            Title = string.IsNullOrWhiteSpace(gameTitle) ? "画像からポケモンを選ぶ" : $"画像からポケモンを選ぶ（{gameTitle}）";
            ApplyFilter();
            if (current is not null && _candidates.Contains(current))
            {
                PokemonListBox.SelectedItem = current;
                PokemonListBox.ScrollIntoView(current);
            }

            Loaded += async (_, _) =>
            {
                FilterTextBox.Focus();
                await DownloadSpritesAsync();
            };
            Closed += (_, _) => _cancellation.Cancel();
        }

        private async Task DownloadSpritesAsync()
        {
            int missing = _candidates.Count(entry => entry.Sprite is null);
            if (missing == 0)
            {
                return;
            }

            StatusText.Text = $"ドット絵をダウンロードしています（{missing}件）…";
            try
            {
                await PokemonDatabase.DownloadMissingSpritesAsync(_candidates, _cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            int stillMissing = _candidates.Count(entry => entry.Sprite is null);
            StatusText.Text = stillMissing == 0
                ? string.Empty
                : $"{stillMissing}件のドット絵を取得できませんでした（ネット接続を確認してください）。";
        }

        private void ApplyFilter()
        {
            string filter = FilterTextBox.Text;
            List<PokemonEntry> items = _candidates.Where(entry => PokemonDatabase.Matches(entry, filter)).ToList();
            PokemonListBox.ItemsSource = items;
            CountText.Text = $"{items.Count} / {_candidates.Count}種";
            if (items.Count == 1)
            {
                PokemonListBox.SelectedIndex = 0;
            }
        }

        private void FilterTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyFilter();
        }

        private void SelectButton_Click(object sender, RoutedEventArgs e)
        {
            Accept();
        }

        private void PokemonListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (PokemonListBox.SelectedItem is not null)
            {
                Accept();
            }
        }

        private void Accept()
        {
            if (PokemonListBox.SelectedItem is not PokemonEntry entry)
            {
                MessageBox.Show(this, "ポケモンを選んでください。", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            SelectedPokemon = entry;
            DialogResult = true;
        }
    }
}
