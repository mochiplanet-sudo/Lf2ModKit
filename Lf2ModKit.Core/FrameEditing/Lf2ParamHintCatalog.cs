using System.Globalization;

namespace Lf2ModKit.Core.FrameEditor;

public static class Lf2ParamHintCatalog
{
    private static readonly Dictionary<string, string> KeyHints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pic"] = "圖片編號：對應 <bmp> 裡 file(start-end) 切出來的圖格序號。",
        ["state"] = "動作狀態碼：決定物理與引擎行為（如 0 站立、1 移動、3 攻擊、3000 氣功飛行、1001 手持武器）。",
        ["wait"] = "停留時間：此影格顯示的 tick 數（實際約 wait + 1 格時間）。",
        ["next"] = "下一個影格 ID：0 接下一格、999 結束動作、1000 氣功消散銷毀，負數為反向面向跳轉。",
        ["dvx"] = "水平速度／推力：影格本身移動速度，在 <i / itr> 裡則是擊中對手的水平擊飛力道。",
        ["dvy"] = "垂直速度／浮空力：負數往上跳或浮空，在氣功中會每 tick 累加重力；在 itr 裡是擊飛高度。",
        ["dvz"] = "縱深移動速度：控制角色往畫面上／下（Z 軸）移動。",
        ["centerx"] = "中心點 X：腳底／氣功對齊原點的水平像素座標（未寫時套用 default_centerx）。",
        ["centery"] = "中心點 Y：腳底／氣功對齊原點的垂直像素座標（未寫時套用 default_centery）。",
        ["mp"] = "魔力消耗：進入此影格時扣除的 MP（負值為回魔）。",
        ["sound"] = "音效路徑：進入此影格時播放的音效（LF2R 為 mp3/...）。",
        ["hit_a"] = "按攻擊跳轉（或氣功最大命中次數）：在角色招式代表按下攻擊鍵跳往的影格；在氣功中則與 hit_d 搭配。",
        ["hit_d"] = "按防禦跳轉（或氣功命中後跳轉）：角色按防禦切換影格；氣功 hit_a > 0 命中時會跳到此影格。",
        ["hit_j"] = "按跳躍跳轉（或氣功貫穿參數）：角色按下跳躍鍵切換影格。",
        ["hit_Fa"] = "招式分支：輸入「防+前+攻」跳往的影格。",
        ["hit_Ua"] = "招式分支：輸入「防+上+攻」跳往的影格。",
        ["hit_Da"] = "招式分支：輸入「防+下+攻」跳往的影格。",
        ["hit_Fj"] = "招式分支：輸入「防+前+跳」跳往的影格。",
        ["hit_Uj"] = "招式分支：輸入「防+上+跳」跳往的影格。",
        ["hit_Dj"] = "招式分支：輸入「防+下+跳」跳往的影格。",
        ["hit_Ja"] = "招式分支：跳躍或特殊按鍵組合跳往的影格。",
        ["kind"] = "判定種類：bdy 0 為一般受擊；itr 0 一般攻擊、1 抓人、3 強制受擊、5 持武揮砍（傷看 <wsl>）、14 冰凍/牆壁。",
        ["x"] = "左上角 X 座標：相對圖格左上角（0, 0）的水平距離。",
        ["y"] = "左上角 Y 座標：相對圖格左上角（0, 0）的垂直距離。",
        ["w"] = "寬度 (width)：判定框寬度（或在 <bmp> 代表圖集單格邏輯寬度）。",
        ["h"] = "高度 (height)：判定框高度（或在 <bmp> 代表圖集單格邏輯高度）。",
        ["injury"] = "傷害值：命中對手扣除的 HP 數值（itr kind 5 持武揮砍時此欄無效，改看 <wsl>）。",
        ["fall"] = "倒地累積值：累積達 70 左右敵人就會倒地（20 以下多為輕微硬直）。",
        ["bdefend"] = "破防消耗值：敵人防禦時累加的數值，累積滿（約 100）就會破防。",
        ["arest"] = "群體攻擊冷卻：命中後對所有目標共用的攻擊間隔（tick）。",
        ["vrest"] = "單體攻擊冷卻：命中同一個目標後，下次可再打到該目標的間隔（tick）。",
        ["effect"] = "命中特效：0 普通打擊、1 刀刃斬擊血花、2 火焰燃燒、3 冰凍、4 雷電/麻痺、20+ 特殊。",
        ["zwidth"] = "Z 軸判定寬度：擴大攻擊框在上下縱深方向打得到敵人的寬度。",
        ["catchingact"] = "抓人動作：抓人成功時「自己」與「被抓者」各自的起始動作影格（雙參數）。",
        ["caughtact"] = "被抓動作：雙參數，指定抓住與被抓時的對應影格。",
        ["oid"] = "物件 ID (oid)：opoint 要生成哪一個 _data.txt 註冊的氣功或角色編號。",
        ["action"] = "起始影格：opoint 生成物件後從對方的哪個影格開始播放（如 0 或 20）。",
        ["facing"] = "朝向與數量：個位數代表每次生成個數（0/1 為 1 個、2 為 2 個），十位數 10 代表反方向朝向。",
        ["weaponact"] = "武器影格：持武點對應到手中武器檔案的哪一號影格。",
        ["cover"] = "遮擋層級：0 代表武器畫在角色前面，1 代表武器畫在角色背後。",
        ["vaction"] = "被抓者動作：cpoint 被抓方執行的影格。",
        ["aaction"] = "抓方攻擊動作：cpoint 抓人時按下攻擊執行的影格。",
        ["taction"] = "投擲動作：cpoint 丟出對手時的影格。",
        ["name"] = "物件名稱：顯示於遊戲選單或資料清單的名稱（不可含空白）。",
        ["resized"] = "高清倍率：LF2R 預設 3 倍（對應 3x 圖集）。",
        ["default_centerx"] = "預設中心點 X：影格未特別寫 centerx 時套用的預設值。",
        ["default_centery"] = "預設中心點 Y：影格未特別寫 centery 時套用的預設值。",
        ["weapon_hp"] = "武器耐久度：承受揮砍或撞擊的總耐久值。",
        ["weapon_drop_hurt"] = "掉落損耗：武器每次落地碰撞扣除的耐久值。",
        ["weapon_hit_sound"] = "武器命中音效：揮砍打中目標時播放。",
        ["weapon_drop_sound"] = "武器落地音效：掉落撞擊地面時播放。",
        ["weapon_broken_sound"] = "武器損壞音效：耐久歸零碎裂時播放。"
    };

    public static string GetHintAtCaret(string text, int caretIndex)
    {
        if (string.IsNullOrEmpty(text))
            return "游標提示：將打字游標移到任何參數上即可在此查看中文說明。";

        int clamped = Math.Clamp(caretIndex, 0, text.Length);
        int lineStart = text.LastIndexOf('\n', Math.Max(0, clamped - 1));
        lineStart = lineStart < 0 ? 0 : lineStart + 1;
        int lineEnd = text.IndexOf('\n', clamped);
        if (lineEnd < 0) lineEnd = text.Length;

        string line = text[lineStart..lineEnd].TrimEnd('\r');
        int col = Math.Clamp(clamped - lineStart, 0, line.Length);
        string trimmed = line.Trim();

        if (trimmed.StartsWith("//", StringComparison.Ordinal))
            return "註解行（//）：此行不會被遊戲引擎讀取。";
        if (trimmed.StartsWith("<f ", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("<frame>", StringComparison.OrdinalIgnoreCase))
            return "影格起點：<f 編號 動作名>（連續同動作可簡寫為 -）。";
        if (trimmed.StartsWith("<wsl", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("entry", StringComparison.OrdinalIgnoreCase))
            return "<wsl> 武器強度表：entry 編號 標籤 後接各武器攻擊參數（itr kind 5 時以這裡的數值為準）。";

        var tokens = TokenizeLine(line);
        if (tokens.Count == 0)
            return "游標提示：將打字游標移到任何參數上即可在此查看中文說明。";

        int hitIdx = -1;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (col >= tokens[i].Start && col <= tokens[i].End)
            {
                hitIdx = i;
                break;
            }
        }
        if (hitIdx < 0)
        {
            for (int i = tokens.Count - 1; i >= 0; i--)
            {
                if (col >= tokens[i].Start) { hitIdx = i; break; }
            }
        }
        if (hitIdx < 0) return "游標提示：將打字游標移到任何參數上即可在此查看中文說明。";

        string curClean = tokens[hitIdx].Text.TrimEnd(':');
        if (KeyHints.TryGetValue(curClean, out string? directHint))
        {
            string? nextVal = hitIdx + 1 < tokens.Count ? tokens[hitIdx + 1].Text : null;
            return BuildContextualHint(curClean, nextVal, directHint, trimmed);
        }

        // 若游標停在數值上，往前找一個關鍵字
        if (hitIdx > 0)
        {
            string prevClean = tokens[hitIdx - 1].Text.TrimEnd(':');
            if (KeyHints.TryGetValue(prevClean, out string? prevHint))
                return BuildContextualHint(prevClean, tokens[hitIdx].Text, prevHint, trimmed);
        }

        return "游標提示：將打字游標移到任何參數（如 state、dvx、fall、bdefend）上即可查看說明。";
    }

    private static string BuildContextualHint(string key, string? valueStr, string baseHint, string lineTrimmed)
    {
        if (key.Equals("state", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(valueStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int st))
        {
            string stDesc = st switch
            {
                0 => "站立 (standing)",
                1 => "走路 (walking)",
                2 => "跑步 (running)",
                3 => "一般攻擊 (attacking)",
                4 => "跳躍 (jumping)",
                5 => "衝刺 (dash)",
                7 => "防禦 (defend)",
                13 => "氣功過渡／冰碎",
                15 => "特殊多段判定",
                17 => "飲品補血狀態",
                18 => "固定位置／無視地形",
                1000 => "武器空中掉落 (in_the_sky)",
                1001 => "武器持於手中 (on_hand)",
                1002 => "武器投擲飛行 (throwing)",
                1003 => "武器落地彈跳 (on_ground)",
                1004 => "武器靜止地面 (可撿起)",
                2000 => "重物空中／投擲",
                2001 => "重物舉起於手",
                2004 => "重物靜止地面",
                3000 => "氣功飛行攻擊",
                3001 => "氣功命中敵人",
                3002 => "氣功被擊中／反彈",
                3003 => "氣功反彈後飛行",
                3004 => "氣功消散",
                3005 => "追蹤／控制型氣功",
                3006 => "穿透飛行攻擊",
                _ => $"自訂或特殊狀態 {st}"
            };
            return $"state {st}（{stDesc}）— {baseHint}";
        }

        if (key.Equals("kind", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(valueStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int kd))
        {
            bool isItr = lineTrimmed.StartsWith("<i", StringComparison.OrdinalIgnoreCase) ||
                         lineTrimmed.Contains("injury", StringComparison.OrdinalIgnoreCase) ||
                         lineTrimmed.Contains("fall", StringComparison.OrdinalIgnoreCase);
            if (isItr)
            {
                string kdDesc = kd switch
                {
                    0 => "0：一般攻擊／氣功碰撞",
                    1 => "1：抓人判定（須搭 catchingact）",
                    3 => "3：強制受擊",
                    5 => "5：持武揮砍範圍（傷害看 <wsl>）",
                    14 => "14：冰柱／實體障礙物",
                    15 => "15：龍捲風吸捲",
                    16 => "16：龍捲風爆發",
                    _ => $"kind {kd}"
                };
                return $"itr kind {kd}（{kdDesc}）— {baseHint}";
            }
        }

        return !string.IsNullOrEmpty(valueStr) && double.TryParse(valueStr, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
            ? $"{key} {valueStr} — {baseHint}"
            : $"{key} — {baseHint}";
    }

    private static List<(int Start, int End, string Text)> TokenizeLine(string line)
    {
        var list = new List<(int, int, string)>();
        int i = 0;
        while (i < line.Length)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i >= line.Length) break;
            int start = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
            list.Add((start, i, line[start..i]));
        }
        return list;
    }
}