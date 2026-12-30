using System.IO;
using AutoGameApprication.Automation;

namespace AutoGameApprication.Recording
{
    /// <summary>録画中の動画 1 本。</summary>
    public interface IVideoClip
    {
        string FilePath { get; }

        /// <summary>tail だけ録り続けてから終える。再生できるファイルができたら true。</summary>
        Task<bool> StopAsync(TimeSpan tail = default);
    }

    /// <summary>自動孵化が終わった理由（動画の残し方を決める）。</summary>
    public enum HatchVideoEnd
    {
        /// <summary>タマゴが無くなって終わった。</summary>
        Completed,

        /// <summary>色違いが見つかった。</summary>
        Shiny,

        /// <summary>End やエラーで途中で止まった。</summary>
        Stopped
    }

    /// <summary>
    /// 自動孵化の工程に合わせて、動画を分けて録画する。
    ///   1_準備.mp4       … 町へ移動 〜 孵化の準備（最初の 1 回だけ。孵化のくり返しに入ったら終わる）
    ///   2_孵化ループ.mp4 … タマゴの補充 〜 孵化 〜 色違いの確認。1 回（5 個）ごとに上書きし、最後の 1 回だけが残る
    ///   色違い_時刻.mp4  … 色違いが見つかった回。上書きしない
    ///   途中_時刻.mp4    … 孵化を始めてから色違いを確かめ終わる前に止まった回。色違いが生まれていたかもしれないので残す
    ///
    /// 色違いかどうかは手持ちの 5 個が全部かえった後にしか分からないので、その回を確かめ終わるまでは上書きしない。
    /// 工程を実行するスレッドから呼ぶ。ファイルを閉じる・名前を変えるのは裏で順に行い、孵化を待たせない。
    /// </summary>
    public sealed class HatchVideoDirector
    {
        /// <summary>色違いが見つかった後、色違いのマークが見えるように録り続ける時間。</summary>
        private static readonly TimeSpan ShinyTail = TimeSpan.FromSeconds(5);

        private readonly Func<string, IVideoClip> _start;
        private readonly Action<string> _log;
        private Task _files = Task.CompletedTask;
        private IVideoClip? _clip;
        private int _clipNumber;
        private bool _inLoop;
        private bool _hatchingSeen;
        private GameState? _previous;

        /// <param name="folder">この実行の動画を入れるフォルダー。</param>
        /// <param name="start">渡したパスへ録画を始める。</param>
        public HatchVideoDirector(string folder, Func<string, IVideoClip> start, Action<string> log)
        {
            Folder = folder;
            _start = start;
            _log = log;
        }

        public string Folder { get; }

        /// <summary>工程を始める直前に呼ぶ（やり直しで同じ工程が続くこともある）。</summary>
        public void OnStep(GameState step)
        {
            GameState? previous = _previous;
            _previous = step;
            switch (step)
            {
                case GameState.Hatching:
                case GameState.CheckShiny:
                case GameState.RefillEgg:
                    if (!_inLoop)
                    {
                        _inLoop = true;
                        Save("1_準備.mp4", overwrite: true);
                    }
                    else if (previous == GameState.CheckShiny && step != GameState.CheckShiny)
                    {
                        EndBatch();
                    }

                    _clip ??= StartClip();
                    _hatchingSeen |= step == GameState.Hatching;
                    break;
                case GameState.FlyToTown:
                case GameState.GatherParents:
                case GameState.GetEggPower:
                case GameState.StartPicnic:
                case GameState.WaitEggGeneration:
                case GameState.SetupParty:
                case GameState.PrepareHatching:
                    if (_inLoop)
                    {
                        // 2 周目からの準備は録らない（1 本目と同じ内容で、容量が大きいため）。
                        EndLoopClip(previous);
                    }
                    else
                    {
                        _clip ??= StartClip();
                    }

                    break;
                default:
                    // 逃がすなど、孵化のくり返しの後の工程は録らない。
                    if (_inLoop)
                    {
                        EndLoopClip(previous);
                    }

                    break;
            }
        }

        /// <summary>
        /// 色違いを残して孵化を続ける時に呼ぶ（色違いの確認の途中）。その回の動画を「色違い_時刻.mp4」として残し、
        /// 次の工程から新しい動画を録り始める。
        /// </summary>
        public void OnShinyKept()
        {
            if (!_inLoop)
            {
                return;
            }

            Save($"色違い_{DateTime.Now:yyyyMMdd_HHmmss}.mp4", overwrite: false, ShinyTail);
            _hatchingSeen = false;
        }

        /// <summary>自動孵化が終わった時に呼ぶ。動画を全部閉じ終わったら完了する。</summary>
        public Task Finish(HatchVideoEnd end)
        {
            if (!_inLoop)
            {
                Save("1_準備.mp4", overwrite: true);
            }
            else if (end == HatchVideoEnd.Shiny)
            {
                Save($"色違い_{DateTime.Now:yyyyMMdd_HHmmss}.mp4", overwrite: false, ShinyTail);
            }
            else
            {
                EndLoopClip(end == HatchVideoEnd.Completed ? _previous : null);
            }

            return _files;
        }

        /// <summary>くり返しの動画を終える。色違いを確かめ終わっていれば最新の回にし、孵化の後で確かめていなければ別に残す。</summary>
        private void EndLoopClip(GameState? previous)
        {
            if (previous == GameState.CheckShiny)
            {
                EndBatch();
            }
            else if (_hatchingSeen)
            {
                Save($"途中_{DateTime.Now:yyyyMMdd_HHmmss}.mp4", overwrite: false);
            }
            else
            {
                Discard();
            }

            _hatchingSeen = false;
        }

        private void EndBatch()
        {
            if (_hatchingSeen)
            {
                Save("2_孵化ループ.mp4", overwrite: true);
            }
            else
            {
                Discard();
            }

            _hatchingSeen = false;
        }

        private IVideoClip StartClip() => _start(Path.Combine(Folder, $"録画中_{++_clipNumber}.mp4"));

        private void Save(string name, bool overwrite, TimeSpan tail = default)
        {
            if (Take() is not { } clip)
            {
                return;
            }

            Task<bool> stopped = clip.StopAsync(tail);
            Enqueue(async () =>
            {
                if (!await stopped.ConfigureAwait(false))
                {
                    return;
                }

                string path = Path.Combine(Folder, name);
                File.Move(clip.FilePath, path, overwrite);
                _log($"動画を保存しました: {path}");
            });
        }

        private void Discard()
        {
            if (Take() is not { } clip)
            {
                return;
            }

            Task<bool> stopped = clip.StopAsync();
            Enqueue(async () =>
            {
                await stopped.ConfigureAwait(false);
                File.Delete(clip.FilePath);
            });
        }

        private IVideoClip? Take()
        {
            IVideoClip? clip = _clip;
            _clip = null;
            return clip;
        }

        private void Enqueue(Func<Task> work)
        {
            Task before = _files;
            _files = Task.Run(async () =>
            {
                await before.ConfigureAwait(false);
                try
                {
                    await work().ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // 前の動画を再生中で上書きできない時など。録画中_番号.mp4 のまま残る。
                    _log($"動画のファイルを整理できませんでした: {exception.Message}");
                }
            });
        }
    }
}
