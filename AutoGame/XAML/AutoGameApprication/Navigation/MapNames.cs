using System.Globalization;
using System.IO;
using System.Text;

namespace AutoGameApprication.Navigation
{
    /// <summary>
    /// そらをとぶの札の名前の読み違いを直す・比べる。
    /// 文字認識は「ブ/プ」「エ/工」「ー/一」「ル/レ」「:/.」などをよく取り違えるので、
    /// 取り違えやすい文字をそろえた「キー」で比べ、知っている名前（地点一覧・地図に登録した名前）の中から一番近いものを選ぶ。
    /// </summary>
    public static class MapNames
    {
        // 文字認識が取り違えやすい文字 → そろえる文字（濁点・半濁点は先に外す）。
        private static readonly Dictionary<char, char> Confusable = new()
        {
            ['工'] = 'エ', ['一'] = 'ー', ['‐'] = 'ー', ['-'] = 'ー', ['―'] = 'ー', ['—'] = 'ー', ['－'] = 'ー', ['~'] = 'ー', ['〜'] = 'ー',
            ['刀'] = 'フ', ['力'] = 'カ', ['口'] = 'ロ', ['夕'] = 'タ', ['二'] = 'ニ', ['八'] = 'ハ', ['卜'] = 'ト', ['ル'] = 'レ',
            ['へ'] = 'ヘ', ['り'] = 'リ', ['も'] = 'モ', ['ベ'] = 'ヘ', ['ぺ'] = 'ヘ', ['ソ'] = 'ン', ['ノ'] = 'ン', ['シ'] = 'ツ',
            ['ァ'] = 'ア', ['ィ'] = 'イ', ['ゥ'] = 'ウ', ['ェ'] = 'エ', ['ォ'] = 'オ', ['ッ'] = 'ツ', ['ャ'] = 'ヤ', ['ュ'] = 'ユ', ['ョ'] = 'ヨ',
            ['0'] = 'O', ['〇'] = 'O', ['o'] = 'O', ['l'] = '1', ['I'] = '1', ['|'] = '1',
        };

        // 「テーブルシティ：西門」の「：」にあたる区切り。
        private static readonly HashSet<char> Separators = new() { ':', '：', '.', '・', '･', ',', '、', ';', '。', '·' };

        // 名前の比べ方に関係のない文字。
        private static readonly HashSet<char> Ignored = new() { '※', '「', '」', '[', ']', '"', '\'', '`' };

        /// <summary>比べるためのキー。区切りは ':' 1 つにそろえる（無ければ ':' 無し）。</summary>
        public static string Key(string text)
        {
            string normalized = text.Normalize(NormalizationForm.FormKC);
            // 濁点・半濁点を外す（ブ・プ → フ）。
            string decomposed = normalized.Normalize(NormalizationForm.FormD);
            var builder = new StringBuilder();
            foreach (char raw in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(raw) == UnicodeCategory.NonSpacingMark || raw is '\u3099' or '\u309A' or '゛' or '゜')
                {
                    continue;
                }

                if (Ignored.Contains(raw))
                {
                    continue;
                }

                if (Separators.Contains(raw) || char.IsWhiteSpace(raw))
                {
                    // 名前の途中の区切りだけ残す（先頭・末尾・続けての区切りは 1 つ）。
                    if (builder.Length > 0 && builder[^1] != ':')
                    {
                        builder.Append(':');
                    }

                    continue;
                }

                char c = Confusable.TryGetValue(raw, out char same) ? same : char.ToUpperInvariant(raw);
                builder.Append(c);
            }

            string key = builder.ToString().Trim(':');
            // 区切りは最初の 1 つだけ意味を持つ。
            int first = key.IndexOf(':');
            return first < 0 ? key : key[..(first + 1)] + key[(first + 1)..].Replace(":", "");
        }

        /// <summary>キーの違い（読み違いの文字数）。区切りの後ろ（「西門」と「西」など）が違うものは別の名前なので大きな値。</summary>
        public static int Difference(string read, string name)
        {
            string a = Key(read);
            string b = Key(name);
            if (a.Length == 0 || b.Length == 0)
            {
                return int.MaxValue;
            }

            // 「南3番エリア」と「南5番エリア」のように数字が違うものは別の地点。
            if (!new string(a.Where(char.IsDigit).ToArray()).Equals(new string(b.Where(char.IsDigit).ToArray()), StringComparison.Ordinal))
            {
                return int.MaxValue;
            }

            // 「北3番エリア」と「南3番エリア」のように方角の字が違うものも別の地点。
            static string Directions(string key) => new(key.Where(c => c is '東' or '西' or '南' or '北' or '中').ToArray());
            if (Directions(a) != Directions(b))
            {
                return int.MaxValue;
            }

            int colonA = a.IndexOf(':');
            int colonB = b.IndexOf(':');
            if (colonA >= 0 && colonB >= 0)
            {
                string tailA = a[(colonA + 1)..];
                string tailB = b[(colonB + 1)..];
                // 「西」「東」「南」「北」のように短い後ろは 1 文字違えば別の地点。長い後ろ（物見塔など）は 1 文字まで読み違いを許す。
                int tailLimit = Math.Min(tailA.Length, tailB.Length) >= 3 ? 1 : 0;
                int tail = EditDistance(tailA, tailB);
                if (tail > tailLimit)
                {
                    return int.MaxValue;
                }

                return EditDistance(a[..colonA], b[..colonB]) + tail;
            }

            if (colonA < 0 && colonB < 0)
            {
                return EditDistance(a, b);
            }

            // 片方だけ区切りがある（区切りを読めなかった）: 区切りの無い方が、もう一方の後ろ（「西門」「東」など）でそのまま終わるときだけ比べる。
            // 「ピケタウン:西」と「ピケタウン」は別の地点。
            string separated = colonA >= 0 ? a : b;
            string plain = colonA >= 0 ? b : a;
            int colon = separated.IndexOf(':');
            string head = separated[..colon];
            string rest = separated[(colon + 1)..];
            if (!plain.EndsWith(rest, StringComparison.Ordinal) || plain.Length <= rest.Length)
            {
                return int.MaxValue;
            }

            return EditDistance(plain[..^rest.Length], head);
        }

        /// <summary>この長さの名前で許す読み違いの文字数。</summary>
        public static int Allowed(string name)
        {
            int length = Key(name).Replace(":", "").Length;
            return length switch
            {
                < 3 => 0,
                < 6 => 1,
                < 10 => 2,
                _ => 3,
            };
        }

        /// <summary>同じ名前とみなせるか（読み違いを少し許す。含む・含まれるだけでは同じにしない）。</summary>
        public static bool Same(string read, string name)
        {
            int difference = Difference(read, name);
            return difference != int.MaxValue && difference <= Math.Min(Allowed(read), Allowed(name));
        }

        /// <summary>
        /// read に一番近い名前を candidates から選ぶ。許す読み違いの中に無いか、同じくらい近いものが 2 つあれば null。
        /// 「コサジの小道灯台」と「コサジの小道 灯台」のように、区切り・空白の有無だけが違うものは同じ名前とみなす（先にある方を返す）。
        /// </summary>
        public static string? Best(string read, IEnumerable<string> candidates)
        {
            string? best = null;
            int bestDifference = int.MaxValue;
            bool tie = false;
            foreach (string candidate in candidates.Distinct())
            {
                int difference = Difference(read, candidate);
                if (difference == int.MaxValue || difference > Math.Min(Allowed(read), Allowed(candidate)))
                {
                    continue;
                }

                if (difference < bestDifference)
                {
                    best = candidate;
                    bestDifference = difference;
                    tie = false;
                }
                else if (difference == bestDifference && Key(candidate).Replace(":", "") != Key(best!).Replace(":", ""))
                {
                    tie = true;
                }
            }

            return tie ? null : best;
        }

        /// <summary>
        /// 地点一覧の地点名から、ゲームの札に出そうな名前を作る。
        /// 「※」を外す、「（パルデア十景）」などの補足を外す、「プラトタウン（：東）」→「プラトタウン:東」、
        /// 「アカデミー（オレンジ／グレープ）」→「オレンジアカデミー」「グレープアカデミー」。
        /// </summary>
        public static IEnumerable<string> ListNames(string listName)
        {
            string name = listName.Replace("※", "").Trim();
            int open = name.IndexOfAny(new[] { '（', '(' });
            int close = name.LastIndexOfAny(new[] { '）', ')' });
            if (open < 0 || close < open)
            {
                yield return name;
                yield break;
            }

            string head = name[..open].Trim();
            string inside = name[(open + 1)..close].Trim();
            if (inside.StartsWith('：') || inside.StartsWith(':'))
            {
                yield return head + ":" + inside[1..].Trim();
                yield return head;
            }
            else if (inside.Contains('／') || inside.Contains('/'))
            {
                foreach (string option in inside.Split('／', '/'))
                {
                    yield return option.Trim() + head;
                }
            }
            else
            {
                yield return head;
            }
        }

        private static List<string>? _listNames;

        /// <summary>実行フォルダーの VisionTemplates/SV/SVそらをとぶ地点一覧.md の地点名（無ければ空）。</summary>
        public static IReadOnlyList<string> DefaultListNames
        {
            get
            {
                if (_listNames is null)
                {
                    var names = new List<string>();
                    try
                    {
                        string path = Path.Combine(AutoGameApprication.Automation.Vision.ScreenTemplateCatalog.DefaultDirectory, new MapReferenceDefinition().FlyPointList);
                        if (File.Exists(path))
                        {
                            names.AddRange(MapReference.ParseFlyPointList(File.ReadAllLines(path)).SelectMany(point => ListNames(point.Name)));
                        }
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                    }

                    _listNames = names.Where(name => name.Length > 0).Distinct().ToList();
                }

                return _listNames;
            }
        }

        public static int EditDistance(string a, string b)
        {
            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++)
            {
                previous[j] = j;
            }

            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                }

                (previous, current) = (current, previous);
            }

            return previous[b.Length];
        }
    }
}
