using System.IO;
using AutoGameApprication.PokemonData;
using Discord;
using Discord.Net;
using Discord.Rest;
using Discord.WebSocket;

namespace AutoGameApprication.EggHatching
{
    /// <summary>Discord からの指示を、アプリで行う側。どのスレッドからも呼ばれるので、画面に触る時は画面のスレッドへ移す。</summary>
    public interface IDiscordCommandHandler
    {
        Task<string> GetStatusAsync();

        Task<string> StopAsync();

        /// <summary>次に孵化させるポケモンを決める。parent が空なら、そのポケモン自身を親にする。ball が空なら、親のボールは選ばない。power は孵化パワーの「あり」「なし」（空なら今の設定のまま）。</summary>
        Task<string> SetNextAsync(string pokemon, string? parent, string? ball, string? power);

        /// <summary>卵孵化（field が false）かフィールドの色違い探し（true）を始める。もう片方が動いていれば、切りのいい所で止めて切りかえる。</summary>
        Task<string> StartAsync(bool field, string? pokemon, string? parent, string? ball, string? power);

        /// <summary>止まっている時に、「/次」の予約をすぐに始める。</summary>
        Task<string> StartNextAsync();

        /// <summary>入力の候補に出すポケモン（今のゲームに出るもの）。</summary>
        IReadOnlyList<PokemonEntry> Candidates { get; }
    }

    /// <summary>
    /// Discord の Bot で「/状態」「/停止」「/開始」「/次」を受ける。PC から Discord へつなぐので、ルーターの設定やサーバーは要らない。
    /// 受け付けるのは、通知の設定に入れたユーザー ID の人だけ。メッセージの中身は読まない（特権インテントは使わない）。
    /// トークンとユーザー ID はログに出さない。
    /// </summary>
    public sealed class DiscordBot
    {
        public static DiscordBot Instance { get; } = new();

        public const string StatusCommand = "状態";
        public const string StopCommand = "停止";
        public const string NextCommand = "次";
        public const string StartCommand = "開始";
        public const string UserCommand = "ユーザー";
        public const string GameCommand = "ソフト";
        private const string HatchSubcommand = "孵化";
        private const string FieldSubcommand = "色違い探し";
        private const string ReservedSubcommand = "予約";
        private const string PokemonOption = "ポケモン";
        private const string ParentOption = "親";
        private const string BallOption = "ボール";
        private const string PowerOption = "孵化パワー";
        private const string SoftwareOption = "ソフト";
        private const string UserOption = "ユーザー";

        private readonly SemaphoreSlim _gate = new(1, 1);
        private DiscordSocketClient? _client;
        private CancellationTokenSource? _starting;
        private ulong _ownerId;
        private volatile IDiscordCommandHandler? _handler;
        private volatile string _state = "つないでいません";

        private DiscordBot()
        {
        }

        /// <summary>画面に出す、今のつながり方。</summary>
        public string State => _state;

        public void Attach(IDiscordCommandHandler handler) => _handler = handler;

        /// <summary>保存済みの設定でつなぎ直す（オフやトークンなしなら切る）。待たずに戻ってよい。例外は投げない。</summary>
        public async Task RestartAsync()
        {
            // 続けて呼ばれた時は、最後の 1 回だけがつなぐ。
            var cancellation = new CancellationTokenSource();
            Interlocked.Exchange(ref _starting, cancellation)?.Cancel();
            await _gate.WaitAsync();
            try
            {
                cancellation.Token.ThrowIfCancellationRequested();
                await DisconnectAsync();
                NotificationSettings settings = NotificationSettings.Load();
                if (!settings.BotEnabled)
                {
                    SetState("オフです");
                    return;
                }

                if (!NotificationSettings.IsUserId(settings.MentionUserId) || !ulong.TryParse(settings.MentionUserId, out _ownerId))
                {
                    SetState("自分のユーザー ID が入っていないので、つなぎません（だれの指示でも受けてしまうのを防ぐため）");
                    return;
                }

                if (settings.GetBotToken() is not { } token)
                {
                    SetState("Bot のトークンが入っていません");
                    return;
                }

                SetState("つないでいます…");
                while (!cancellation.IsCancellationRequested)
                {
                    try
                    {
                        // 先にトークンを確かめる（違うトークンのまま、つなぎ直しをくり返さないように）。
                        await using (var rest = new DiscordRestClient())
                        {
                            await rest.LoginAsync(TokenType.Bot, token);
                        }

                        await ConnectAsync(token);
                        return;
                    }
                    catch (Exception exception) when (exception is ArgumentException or HttpException { HttpCode: System.Net.HttpStatusCode.Unauthorized })
                    {
                        await DisconnectAsync();
                        SetState("トークンが正しくないので、つなげません。Discord の開発者ページで出し直して、入れ直してください");
                        return;
                    }
                    catch (Exception exception)
                    {
                        await DisconnectAsync();
                        SetState($"つなげませんでした（{exception.GetType().Name}）。1 分後にもう一度つなぎます");
                        await Task.Delay(TimeSpan.FromMinutes(1), cancellation.Token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                SetState($"つなげませんでした（{exception.GetType().Name}）");
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>アプリを閉じる時に切る。</summary>
        public void Shutdown()
        {
            _starting?.Cancel();
            _handler = null;
            _ = Task.Run(DisconnectAsync);
        }

        private async Task ConnectAsync(string token)
        {
            var client = new DiscordSocketClient(new DiscordSocketConfig
            {
                GatewayIntents = GatewayIntents.Guilds,
                LogLevel = LogSeverity.Warning
            });
            client.Log += message =>
            {
                // 例外の中身には URL などが入ることがあるので、種類だけを残す。
                AppLog.Write($"[Discord Bot] {message.Severity}: {(message.Exception is null ? message.Message : message.Exception.GetType().Name)}");
                return Task.CompletedTask;
            };
            client.Ready += async () =>
            {
                SetState(client.Guilds.Count == 0
                    ? "つながりましたが、Bot がどのサーバーにも入っていません"
                    : "つながっています");
                foreach (SocketGuild guild in client.Guilds)
                {
                    await RegisterCommandsAsync(guild);
                }
            };
            client.JoinedGuild += async guild =>
            {
                SetState("つながっています");
                await RegisterCommandsAsync(guild);
            };
            client.Disconnected += _ =>
            {
                if (ReferenceEquals(_client, client))
                {
                    SetState("切れました。自動でつなぎ直します");
                }

                return Task.CompletedTask;
            };
            client.Connected += () =>
            {
                SetState("つながっています");
                return Task.CompletedTask;
            };

            // 受け取りの処理で接続を待たせないよう、別のスレッドで行う。
            client.SlashCommandExecuted += command =>
            {
                _ = Task.Run(() => RunCommandAsync(command));
                return Task.CompletedTask;
            };
            client.AutocompleteExecuted += interaction =>
            {
                _ = Task.Run(() => SuggestAsync(interaction));
                return Task.CompletedTask;
            };
            _client = client;
            await client.LoginAsync(TokenType.Bot, token);
            await client.StartAsync();
        }

        private async Task DisconnectAsync()
        {
            DiscordSocketClient? client = Interlocked.Exchange(ref _client, null);
            if (client is null)
            {
                return;
            }

            try
            {
                await client.StopAsync();
                await client.DisposeAsync();
            }
            catch (Exception exception)
            {
                AppLog.Write($"[Discord Bot] 切る時のエラー: {exception.GetType().Name}");
            }
        }

        /// <summary>Discord に登録するコマンド。</summary>
        internal static ApplicationCommandProperties[] BuildCommands() => new ApplicationCommandProperties[]
        {
            new SlashCommandBuilder().WithName(StatusCommand).WithDescription("自動孵化の今の様子を見る").Build(),
            new SlashCommandBuilder().WithName(StopCommand).WithDescription("動いている自動孵化・色違い探しを止める").Build(),
            new SlashCommandBuilder().WithName(StartCommand).WithDescription("自動孵化か、フィールドの色違い探しに切りかえて始める")
                .AddOption(new SlashCommandOptionBuilder().WithName(HatchSubcommand).WithDescription("自動孵化を始める（色違い探しは切りのいい所で止める）")
                    .WithType(ApplicationCommandOptionType.SubCommand)
                    .AddOption(PokemonOption, ApplicationCommandOptionType.String, "孵化させるポケモン（省くと、アプリで選んであるポケモン）", isRequired: false, isAutocomplete: true)
                    .AddOption(ParentOption, ApplicationCommandOptionType.String, "親にするポケモン（進化した後のポケモンを親にする時だけ）", isRequired: false, isAutocomplete: true)
                    .AddOption(BallBuilder())
                    .AddOption(PowerBuilder()))
                .AddOption(new SlashCommandOptionBuilder().WithName(FieldSubcommand).WithDescription("フィールドの色違い探しを始める（孵化は切りのいい所で止める）")
                    .WithType(ApplicationCommandOptionType.SubCommand))
                .AddOption(new SlashCommandOptionBuilder().WithName(ReservedSubcommand).WithDescription("止まっている時に、「/次」で予約したポケモンの孵化をすぐに始める")
                    .WithType(ApplicationCommandOptionType.SubCommand))
                .Build(),
            new SlashCommandBuilder().WithName(NextCommand).WithDescription("色違いが生まれた後、次に孵化させるポケモンを決める")
                .AddOption(PokemonOption, ApplicationCommandOptionType.String, "次に孵化させるポケモン（「取り消し」で予約を消す）", isRequired: true, isAutocomplete: true)
                .AddOption(ParentOption, ApplicationCommandOptionType.String, "親にするポケモン（進化した後のポケモンを親にする時だけ）", isRequired: false, isAutocomplete: true)
                .AddOption(BallBuilder())
                .AddOption(PowerBuilder())
                .Build(),
            new SlashCommandBuilder().WithName(UserCommand).WithDescription("ソフトを起動する Switch のユーザーを決める（何も選ばなければ、今の設定を見る）")
                .AddOption(ChoiceBuilder(SoftwareOption, "どのソフトのユーザーか", ConsoleUserSettings.Software))
                .AddOption(UserOption, ApplicationCommandOptionType.String, "ユーザーの名前か、選ぶ画面で左から何番目か（1〜8）", isRequired: false)
                .Build(),
            new SlashCommandBuilder().WithName(GameCommand).WithDescription("自動操作で使うゲームを決める（何も選ばなければ、今の設定を見る）")
                .AddOption(ChoiceBuilder(SoftwareOption, "使うゲーム", ConsoleUserSettings.Games))
                .Build()
        };

        private static SlashCommandOptionBuilder BallBuilder() =>
            ChoiceBuilder(BallOption, "親のボール（省くとおまかせ。生まれるポケモンも同じボールになる）", BallIcons.Names);

        private static SlashCommandOptionBuilder PowerBuilder() =>
            ChoiceBuilder(PowerOption, "あり: 食事をしてから集める / なし: 食事をしない（お金がかからない。省くと今の設定）", new[] { NextHatchTarget.PowerOn, NextHatchTarget.PowerOff });

        /// <summary>決まった中から選ぶ、省ける項目（Discord の上限の 25 個まで）。</summary>
        private static SlashCommandOptionBuilder ChoiceBuilder(string name, string description, IReadOnlyList<string> choices)
        {
            var option = new SlashCommandOptionBuilder().WithName(name).WithType(ApplicationCommandOptionType.String)
                .WithDescription(description).WithRequired(false);
            foreach (string choice in choices.Take(25))
            {
                option.AddChoice(choice, choice);
            }

            return option;
        }

        private static async Task RegisterCommandsAsync(SocketGuild guild)
        {
            try
            {
                await guild.BulkOverwriteApplicationCommandAsync(BuildCommands());
            }
            catch (Exception exception)
            {
                AppLog.Write($"[Discord Bot] コマンドを登録できませんでした（{exception.GetType().Name}）。Bot をサーバーに入れる時に applications.commands を付けたか確かめてください。");
            }
        }

        private async Task RunCommandAsync(SocketSlashCommand command)
        {
            try
            {
                if (command.User.Id != _ownerId)
                {
                    AppLog.Write("[Discord Bot] 設定した人ではない人の指示を断りました。");
                    await command.RespondAsync("この Bot は、持ち主の指示だけを受け付けます。", ephemeral: true);
                    return;
                }

                // 返事は 3 秒以内に要るので、先に「考え中」を出す。
                await command.DeferAsync();
                string reply;
                try
                {
                    reply = _handler is { } handler ? await ExecuteAsync(handler, command) : "アプリの準備ができていません。少し待ってからもう一度送ってください。";
                }
                catch (Exception exception)
                {
                    AppLog.Write($"[Discord Bot] 指示を行えませんでした: {exception.GetType().Name}: {exception.Message}");
                    reply = "アプリでエラーが起きて、指示を行えませんでした。アプリのログを確かめてください。";
                }

                string text = reply.Length > 1900 ? reply[..1900] + "…" : reply;
                if (command.CommandName is UserCommand or GameCommand && await RenderUserSettingsAsync() is { } png)
                {
                    using var picture = new MemoryStream(png);
                    await command.FollowupWithFileAsync(picture, "switch_users.png", text, allowedMentions: AllowedMentions.None);
                    return;
                }

                await command.FollowupAsync(text, allowedMentions: AllowedMentions.None);
            }
            catch (Exception exception)
            {
                AppLog.Write($"[Discord Bot] 返事を送れませんでした（{exception.GetType().Name}）。");
            }
        }

        /// <summary>今の設定の画面の画像。作れなければ null（返事は文字だけにする）。</summary>
        private static async Task<byte[]?> RenderUserSettingsAsync()
        {
            try
            {
                return await System.Windows.Application.Current.Dispatcher.InvokeAsync(ConsoleUsersPanel.RenderSaved);
            }
            catch (Exception exception)
            {
                AppLog.Write($"[Discord Bot] 設定の画像を作れませんでした（{exception.GetType().Name}）。");
                return null;
            }
        }

        private static Task<string> ExecuteAsync(IDiscordCommandHandler handler, SocketSlashCommand command)
        {
            SocketSlashCommandDataOption? sub = command.Data.Options.FirstOrDefault(option => option.Type == ApplicationCommandOptionType.SubCommand);
            string? Option(string name) => (sub?.Options ?? command.Data.Options).FirstOrDefault(option => option.Name == name)?.Value as string;
            AppLog.Write($"[Discord Bot] 「/{command.CommandName}」を受けました。");
            return command.CommandName switch
            {
                StatusCommand => handler.GetStatusAsync(),
                StopCommand => handler.StopAsync(),
                StartCommand when sub?.Name == ReservedSubcommand => handler.StartNextAsync(),
                StartCommand => handler.StartAsync(sub?.Name == FieldSubcommand, Option(PokemonOption), Option(ParentOption), Option(BallOption), Option(PowerOption)),
                NextCommand => handler.SetNextAsync(Option(PokemonOption) ?? string.Empty, Option(ParentOption), Option(BallOption), Option(PowerOption)),
                UserCommand => Task.FromResult(ConsoleUserSettings.SetUserFromDiscord(Option(SoftwareOption), Option(UserOption))),
                GameCommand => Task.FromResult(ConsoleUserSettings.SetGameFromDiscord(Option(SoftwareOption))),
                _ => Task.FromResult("知らないコマンドです。")
            };
        }

        private async Task SuggestAsync(SocketAutocompleteInteraction interaction)
        {
            try
            {
                IReadOnlyList<PokemonEntry> candidates = interaction.User.Id == _ownerId && _handler is { } handler
                    ? handler.Candidates
                    : Array.Empty<PokemonEntry>();
                await interaction.RespondAsync(Suggest(candidates, interaction.Data.Current.Value as string).Select(name => new AutocompleteResult(name, name)));
            }
            catch (Exception exception)
            {
                AppLog.Write($"[Discord Bot] 候補を送れませんでした（{exception.GetType().Name}）。");
            }
        }

        /// <summary>入力の途中の文字に合うポケモンの名前（Discord の上限の 25 件まで）。ひらがなでも探せる。</summary>
        internal static IReadOnlyList<string> Suggest(IReadOnlyList<PokemonEntry> candidates, string? text)
        {
            string filter = ToKatakana(text?.Trim() ?? string.Empty);
            return candidates.Where(entry => PokemonDatabase.Matches(entry, filter))
                .OrderByDescending(entry => entry.Name.StartsWith(filter, StringComparison.Ordinal))
                .Select(entry => entry.Name)
                .Distinct()
                .Take(25)
                .ToList();
        }

        internal static string ToKatakana(string text) =>
            new(text.Select(c => c is >= 'ぁ' and <= 'ゖ' ? (char)(c + 0x60) : c).ToArray());

        private void SetState(string state)
        {
            if (_state != state)
            {
                _state = state;
                AppLog.Write($"[Discord Bot] {state}");
            }
        }
    }
}
