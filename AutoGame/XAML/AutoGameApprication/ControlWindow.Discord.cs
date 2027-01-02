using AutoGameApprication.EggHatching;
using AutoGameApprication.PokemonData;

namespace AutoGameApprication
{
    // Discord の Bot からの指示を、画面のスレッドで行う。
    public partial class ControlWindow : IDiscordCommandHandler
    {
        private const string SwordShieldReply = "今はソード・シールドのプロジェクトを開いています。この指示は、スカーレット・バイオレットのプロジェクトで使えます。";

        private void StartDiscordBot()
        {
            DiscordBot.Instance.Attach(this);
            _ = Task.Run(DiscordBot.Instance.RestartAsync);
        }

        IReadOnlyList<PokemonEntry> IDiscordCommandHandler.Candidates => PokemonDatabase.ForGame(_mainWindow.Settings.GameTitleId);

        Task<string> IDiscordCommandHandler.GetStatusAsync() => Dispatcher.InvokeAsync(() =>
            _autoGameWindow?.DescribeForDiscord() ?? "今は動いていません（AUTO の画面を開いていません）。").Task;

        Task<string> IDiscordCommandHandler.StopAsync() => Dispatcher.InvokeAsync(() =>
            _autoGameWindow?.StopFromDiscord() ?? "今は動いていません。").Task;

        Task<string> IDiscordCommandHandler.SetNextAsync(string pokemon, string? parent, string? ball, string? power) => Dispatcher.InvokeAsync(() =>
        {
            if (IsSwordShield)
            {
                return SwordShieldReply;
            }

            if (_autoGameWindow is null)
            {
                ShowAutoGameWindow();
            }

            // キャラクター移動やデバッグの画面がコントローラーを使っている間は、始めずに予約だけする。
            return _autoGameWindow!.SetNextFromDiscord(pokemon, parent, ball, power, controllerBusy: _switchController?.IsAutomaticMode == true);
        }).Task;

        Task<string> IDiscordCommandHandler.StartAsync(bool field, string? pokemon, string? parent, string? ball, string? power) => Dispatcher.InvokeAsync(() =>
        {
            if (IsSwordShield)
            {
                return SwordShieldReply;
            }

            if (_autoGameWindow is null)
            {
                ShowAutoGameWindow();
            }

            return _autoGameWindow!.SwitchFromDiscord(field, pokemon, parent, ball, power, controllerBusy: _switchController?.IsAutomaticMode == true);
        }).Task;

        Task<string> IDiscordCommandHandler.StartNextAsync() => Dispatcher.InvokeAsync(() =>
            _autoGameWindow?.StartReservedFromDiscord(controllerBusy: _switchController?.IsAutomaticMode == true) ?? "予約はありません。").Task;
    }
}
