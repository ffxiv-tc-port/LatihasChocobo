using System;

namespace LatihasChocobo;

// 本檔假設與契約：
// - 純函式，不碰 Dalamud／遊戲；離線探針直接編進這個檔驗規則表。
// - 道具／能力編號＝台服 ChocoboRaceItem／ChocoboRaceAbility 的 row id；圖示對照由探針對 exd-tc 7.30 校準。
// - 能力每場只能用一次（陸行鳥乙太藥說明「將一個已使用的能力恢復」），所以規則是「等到值得才用」。
// - 回傳的 Reason 一律是字串常值，每幀呼叫不配置。
// - Progress＝已跑的路程 %（0＝起跑、100＝終點），來源是任務清單的「進度：N%」；-1＝本場還沒讀到。
//   體力 -1＝本場還沒讀到。比較式都寫成 >=／<=，-1 自然落在「不到門檻」那邊。

[Flags]
internal enum RaceStatus : ushort {
	None = 0,
	Heavy = 1 << 0,       // 加重
	Tireless = 1 << 1,    // 體力消耗無效
	Frenzied = 1 << 2,    // 失控
	Lamed = 1 << 3,       // 動搖
	Silenced = 1 << 4,    // 能力封印
	ItemSealed = 1 << 5,  // 道具封印
	SuperSprint = 1 << 6, // 超級衝刺
}

internal struct RaceSituation {
	public float Hp, Progress;
	public bool SpeedHigh;
	public RaceStatus Status;
	public bool StatusKnown;
	public int RivalsNear;
	public bool RivalAhead, RivalAheadClose, RivalBehindNear, RivalBehind, CofferAhead;
	public bool HoldingItem;
	public float ItemHeldSeconds;
	// 持有的道具這一幀還沒到時機（由 DecideItem 算出後填入，給「道具變換」用）。
	public bool ItemWaiting;
	public bool AnyAbilitySpent;

	public readonly bool Has(RaceStatus s) => (Status & s) != 0;
}

internal readonly record struct ResultEntry(int Rank, string? Name, string? Time, float Seconds, bool Self);

internal readonly record struct TacticDecision(bool Use, string Reason, bool Fallback = false) {
	public static readonly TacticDecision Wait = new(false, "");
	// 判斷不了（例如讀不到狀態）：呼叫端退回舊做法。
	public static readonly TacticDecision Unknown = new(false, "", true);
}

internal static class RaceTactics {
	public const int NoItemIcon = 70101;
	public const float NearRange = 10f, AheadRange = 60f, AheadCloseRange = 8f, AheadCloseLateral = 2.5f;
	// 道具箱只算擋在路線上的（太寬＝幾乎每一幀都「前方有道具箱」，好道具被當成要騰位子丟掉）。
	public const float BehindRange = 20f, CofferRange = 20f, CofferLateral = 4f;
	public const float MaxHoldSeconds = 30f, DumpProgress = 95f, ParadigmHoldSeconds = 5f;
	// 配速：每 1% 路程的體力消耗（放開加速＝巡航、按住加速）。本場量到夠多就用實測（DrainMeter），否則用上一場或下面的預設值。
	// 預設＝台服實機各場開場 10% 之後的中位數（巡航 1.0～1.3、按住 1.2～1.7）。
	public const float DefaultCruiseDrain = 1.1f, DefaultSprintDrain = 1.45f;
	public const float PaceLateAll = 80f, PaceEmptyHp = 3f;
	// 撐不到終點時留給巡航的體力比例（剩餘路程 × 巡航耗量 × 此值）；按住中再寬 PaceHysteresis 點才放開。
	// 實測加速每 1% 路程省的時間遠大於巡航省的（體力 0 時 15 秒／10%、巡航約 11、加速約 9），所以不是「巡航撐到終點才准加速」。
	public const float PaceReserveFraction = 0.25f, PaceHysteresis = 2f;
	// 耗量的合理範圍（台服實測巡航 1.0～1.3、加速 1.2～1.7）；實測值落在範圍外＝被污染，不採用。
	public const float CruiseDrainMin = 0.8f, CruiseDrainMax = 1.6f, SprintDrainMin = 1.0f, SprintDrainMax = 2.2f, SprintOverCruiseMin = 0.1f;
	// 超級衝刺：體力夠撐到終點（每 1% 路程約耗 SuperSprintHpPerProgress 體力，實測下限）才提早用；否則留到終盤。體力太少開了只撐一兩秒。
	public const float SuperSprintEarliest = 50f, SuperSprintHpPerProgress = 3f, SuperSprintLate = 80f, SuperSprintMinHp = 5f;
	// 進賽道後這麼多秒內，本場第一筆超過 StaleProgressMax 的進度當成舊畫面殘留。
	public const float StaleProgressSeconds = 3f, StaleProgressMax = 20f;

	public static readonly int[] ItemIcons = [70101, 70102, 70104, 70105, 70108, 70107, 70109, 70103, 70106, 70110, 70111, 70112];

	/// <summary>道具格圖示 → 道具 id：0＝沒有道具，-1＝不是賽鳥道具圖示。</summary>
	public static int ItemFromIcon(int icon) {
		for (var i = 0; i < ItemIcons.Length; i++)
			if (ItemIcons[i] == icon) return i;
		return -1;
	}

	/// <summary>能力格圖示 → 能力 id（Icon＝70000＋id）；0＝不是賽鳥能力圖示。</summary>
	public static int AbilityFromIcon(int icon) => icon is >= 70001 and <= 70067 ? icon - 70000 : 0;

	/// <summary>能力 id → ChocoboRaceAbilityType；0＝未知。</summary>
	public static int AbilityType(int id) => id switch {
		>= 1 and <= 27 => (id - 1) / 3 + 1,
		>= 28 and <= 30 => 10,
		>= 31 and <= 35 => 11,
		>= 36 and <= 40 => 12,
		>= 41 and <= 43 => 13,
		>= 44 and <= 46 => 14,
		47 => 15,
		>= 48 and <= 50 => 16,
		51 => 17,
		>= 52 and <= 54 => 18,
		>= 55 and <= 57 => 19,
		58 => 20,
		>= 59 and <= 61 => 21,
		>= 62 and <= 64 => 22,
		>= 65 and <= 67 => 23,
		_ => 0,
	};

	public static bool IsActiveAbility(int id) => AbilityType(id) is >= 1 and <= 9 or >= 16 and <= 20;

	public static RaceStatus FromStatusId(uint statusId) => statusId switch {
		630 => RaceStatus.Heavy,
		631 => RaceStatus.Tireless,
		632 => RaceStatus.Frenzied,
		633 => RaceStatus.Lamed,
		634 => RaceStatus.Silenced,
		635 => RaceStatus.ItemSealed,
		1058 => RaceStatus.SuperSprint,
		_ => RaceStatus.None,
	};

	/// <summary>材質路徑（例 <c>ui/icon/070000/070101_hr1.tex</c>）最後一段開頭的 6 位數字；讀不出回 -1。</summary>
	public static int ParseIconId(ReadOnlySpan<byte> path) {
		var slash = path.LastIndexOf((byte)'/');
		var name = slash >= 0 ? path[(slash + 1)..] : path;
		if (name.Length < 6) return -1;
		var v = 0;
		for (var i = 0; i < 6; i++) {
			var c = name[i];
			if (c is < (byte)'0' or > (byte)'9') return -1;
			v = v * 10 + (c - '0');
		}
		return name.Length == 6 || name[6] is (byte)'.' or (byte)'_' ? v : -1;
	}

	/// <summary>
	/// UTF-8 → UTF-16，結果與 <c>Encoding.UTF8.GetString</c>（＝CS <c>Utf8String.ToString()</c>）逐字相同。
	/// UTF-8 每個位元組最多解出一個 UTF-16 字元 ⇒ 位元組數放得進 <paramref name="buf"/> 就不配置；太長才配置一次。
	/// </summary>
	public static ReadOnlySpan<char> DecodeUtf8(ReadOnlySpan<byte> utf8, Span<char> buf) {
		if (utf8.IsEmpty) return ReadOnlySpan<char>.Empty;
		if (utf8.Length <= buf.Length) return buf[..System.Text.Encoding.UTF8.GetChars(utf8, buf)];
		return System.Text.Encoding.UTF8.GetString(utf8).AsSpan();
	}

	/// <summary>任務清單文字「進度：N%」→ 已跑的路程 N（遊戲顯示的就是已跑的，越跑越大）；不是這行或讀不出回 false。</summary>
	public static bool ParseTodoProgress(ReadOnlySpan<char> text, out int pct) {
		pct = 0;
		const string prefix = "進度：";
		// 最後一字是百分號（全形或半形都照舊做法直接去掉，不比對）。
		if (!text.StartsWith(prefix) || text.Length < prefix.Length + 2) return false;
		return int.TryParse(text[prefix.Length..^1], out pct) && pct is >= 0 and <= 100;
	}

	/// <summary>
	/// 結果視窗 RaceChocoboResult 的 AtkValues（台服 7.30，8 列）：[9]＝自己那一列、[10+名次]＝該名次是哪一列、[18+列]＝名次（0 起算）、
	/// [26+列]＝名次文字（前三名是空字串、其餘「第N」）、[50+列]＝完賽時間。[17] 是最後一名那一列（不是自己）。
	/// 名次、文字、名次→列三者對不上就回 -1（版面變了）。
	/// <paramref name="intAt"/>／<paramref name="strAt"/> 回 null＝那一格不是該型別。
	/// </summary>
	public static int ResultRank(int count, Func<int, int?> intAt, Func<int, string?> strAt, out string? time) {
		time = null;
		if (count < ResultTimeBase + ResultRows) return -1;
		if (intAt(ResultSelfRow) is not { } row || row is < 0 or >= ResultRows) return -1;
		if (intAt(ResultRankBase + row) is not { } r0 || r0 is < 0 or >= ResultRows) return -1;
		var text = strAt(ResultRankTextBase + row);
		if (text == null || text != (r0 < 3 ? "" : $"第{r0 + 1}")) return -1;
		if (intAt(ResultOrderBase + r0) != row) return -1;
		time = strAt(ResultTimeBase + row);
		return r0 + 1;
	}

	public const int ResultRows = 8, ResultSelfRow = 9, ResultOrderBase = 10, ResultRankBase = 18, ResultRankTextBase = 26, ResultNameBase = 42, ResultTimeBase = 50;

	/// <summary>
	/// 結果視窗 8 列依名次排進 <paramref name="into"/>（[0]＝第一名）：名字在 [42+列]、時間在 [50+列]。
	/// 名次→列、列→名次任一對不上回 false（版面變了），<paramref name="into"/> 內容作廢。
	/// </summary>
	public static bool ResultTable(int count, Func<int, int?> intAt, Func<int, string?> strAt, ResultEntry[] into) {
		if (count < ResultTimeBase + ResultRows || into.Length < ResultRows) return false;
		var self = intAt(ResultSelfRow) ?? -1;
		for (var r = 0; r < ResultRows; r++) {
			if (intAt(ResultOrderBase + r) is not { } row || row is < 0 or >= ResultRows) return false;
			if (intAt(ResultRankBase + row) != r) return false;
			var time = strAt(ResultTimeBase + row);
			into[r] = new ResultEntry(r + 1, strAt(ResultNameBase + row), time, ParseRaceTime(time), row == self);
		}
		return true;
	}

	/// <summary>
	/// 自己落後第一名幾秒、與對手完賽時間中位數差幾秒（正＝比中位數慢）。名次受對手強弱影響大，中位數差比較看得出自己跑得好不好。
	/// 自己、第一名或所有對手的時間讀不到回 false。
	/// </summary>
	public static bool ResultGaps(ResultEntry[] table, out float behindFirst, out float vsMedian) {
		behindFirst = vsMedian = 0;
		var self = -1f;
		Span<float> rivals = stackalloc float[ResultRows];
		var n = 0;
		foreach (var e in table) {
			if (e.Self) self = e.Seconds;
			else if (e.Seconds >= 0 && n < rivals.Length) rivals[n++] = e.Seconds;
		}
		if (self < 0 || n == 0 || table.Length == 0 || table[0].Seconds < 0) return false;
		rivals = rivals[..n];
		rivals.Sort();
		var median = n % 2 == 1 ? rivals[n / 2] : (rivals[n / 2 - 1] + rivals[n / 2]) / 2f;
		behindFirst = self - table[0].Seconds;
		vsMedian = self - median;
		return true;
	}

	/// <summary>完賽時間「分:秒.百分秒」（例 1:47.96）→ 秒；讀不出回 -1。</summary>
	public static float ParseRaceTime(string? text) {
		if (string.IsNullOrEmpty(text)) return -1;
		var colon = text.IndexOf(':');
		if (colon <= 0) return -1;
		if (!int.TryParse(text.AsSpan(0, colon), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var min)) return -1;
		if (!float.TryParse(text.AsSpan(colon + 1), System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var sec) || sec >= 60) return -1;
		return min * 60 + sec;
	}

	/// <summary>道具還沒到時機時在等的條件（<see cref="ItemReady"/> 的理由字串）；空字串＝沒有條件、拿到就用。</summary>
	public static string ItemWaitFor(int itemId, in RaceSituation s) {
		ItemReady(itemId, s, out var reason);
		return reason;
	}

	/// <summary>
	/// 主動能力在等的條件（給介面顯示）。契約：文字要與 <see cref="DecideAbility"/> 的門檻一致，改門檻要一起改。
	/// </summary>
	public static string AbilityWaitFor(int abilityId) => AbilityType(abilityId) switch {
		1 => "進度 10% 後、體力 50% 以下或進度 60% 以上",
		2 => "體力低到補量不溢出",
		3 => "身上有弱化",
		4 => "加重",
		5 => "失控",
		6 => "進度 35% 以上",
		7 => "手上沒道具且前方有對手",
		8 or 9 or 16 => "附近有對手或進度 90% 以上",
		17 => "手上道具 5 秒以上等不到時機",
		18 => "前方有對手",
		19 => "附近有對手",
		20 => "進度 50% 後體力夠撐到終點，或進度 80% 以上",
		_ => "被動能力（不用按）",
	};

	public static bool AcceptProgressReading(int pct, bool firstThisRace, float secondsSinceRaceEntry) =>
		!(firstThisRace && secondsSinceRaceEntry < StaleProgressSeconds && pct > StaleProgressMax);

	/// <summary>
	/// 配速：這一幀要不要按住加速。<paramref name="sprinting"/>＝上一幀的決定（遲滯用）；<paramref name="cruiseDrain"/>／<paramref name="sprintDrain"/>＝每 1% 路程的體力消耗。
	/// 體力夠全程加速就全開；否則加速到只剩「剩餘路程 × 巡航耗量 × <see cref="PaceReserveFraction"/>」為止，之後巡航，終盤（≥80%）全開直到見底。
	/// 不要求巡航撐得到終點：滿體力連巡航全程都不夠（約 1.1×100），那種規則等於整場不加速。體力或進度不知道＝Unknown，呼叫端照舊做法。
	/// 刻意不看「超速」：ChocoboPilot 實測躲超速損失的時間比省下的體力多。
	/// </summary>
	public static TacticDecision DecidePace(float hp, float progress, RaceStatus status, bool sprinting, float cruiseDrain, float sprintDrain) {
		if (hp < 0 || progress < 0) return TacticDecision.Unknown;
		if ((status & (RaceStatus.Tireless | RaceStatus.SuperSprint)) != 0) return new(true, "體力消耗無效或超級衝刺中");
		if (hp <= PaceEmptyHp) return new(false, "體力見底");
		var remaining = 100f - progress;
		sprintDrain = Math.Max(sprintDrain, cruiseDrain + SprintOverCruiseMin);
		if (hp >= remaining * sprintDrain) return new(true, "體力夠全程加速到終點");
		if (progress >= PaceLateAll) return new(true, "終盤");
		var reserve = PaceReserveFraction * remaining * cruiseDrain;
		if (hp - reserve >= (sprinting ? -PaceHysteresis : 0f)) return new(true, "體力高於保留量");
		return new(false, "保留體力：低於保留量");
	}

	public static TacticDecision DecideItem(int itemId, in RaceSituation s) {
		if (itemId <= 0 || s.Has(RaceStatus.ItemSealed)) return TacticDecision.Wait;
		var ready = ItemReady(itemId, s, out var reason);
		if (ready) return new(true, reason);
		if (s.Progress >= DumpProgress) return new(true, "終點前用掉");
		if (IsKeeper(itemId)) return TacticDecision.Wait;
		if (s.CofferAhead) return new(true, "前方有道具箱：持有道具時撿到的道具會被吞掉");
		if (s.ItemHeldSeconds >= MaxHoldSeconds) return new(true, "持有過久");
		return TacticDecision.Wait;
	}

	// 等時機比換一個隨機道具值得的：體力類（等到不溢補／見底才用）、體力互換（等體力比前面低）。
	internal static bool IsKeeper(int itemId) => itemId is 1 or 2 or 10;

	private static bool ItemReady(int itemId, in RaceSituation s, out string reason) {
		switch (itemId) {
			case 1:
				reason = "補量不溢出";
				return s.Hp <= 90;
			case 2: // 體力 0 時用還會回一點體力
				reason = "體力見底、終盤或超級衝刺中";
				return !s.Has(RaceStatus.Tireless) && (s.Hp <= 1 || s.Progress >= 88 || s.Has(RaceStatus.SuperSprint));
			case 3:
				reason = "可加速且正前方沒有被擋";
				return !s.Has(RaceStatus.SuperSprint | RaceStatus.Lamed | RaceStatus.Heavy) && !s.RivalAheadClose;
			case 4:
				reason = "已有能力用掉";
				return s.AnyAbilitySpent;
			case 5:
			case 6:
			case 9:
				reason = "前方有對手";
				return s.RivalAhead;
			case 7:
				reason = "附近或後方有對手";
				return s.RivalsNear >= 1 || s.RivalBehindNear;
			case 8:
				reason = "受弱化或終盤衝刺";
				return s.Has(RaceStatus.Heavy | RaceStatus.Frenzied | RaceStatus.Lamed) || s.Progress >= 75;
			case 10:
				reason = "體力低且前方有對手";
				return s.Hp <= 50 && s.RivalAhead;
			case 11:
				reason = "後方有對手";
				return s.RivalBehind;
			default:
				reason = "";
				return true;
		}
	}

	public static TacticDecision DecideAbility(int abilityId, in RaceSituation s) {
		if (!IsActiveAbility(abilityId) || s.Has(RaceStatus.Silenced) || s.Progress <= 5) return TacticDecision.Wait;
		switch (AbilityType(abilityId)) {
			case 1: // 衝刺
				return s.Progress >= 10 && !s.Has(RaceStatus.Lamed | RaceStatus.Frenzied | RaceStatus.SuperSprint | RaceStatus.Tireless)
				       && (s.Hp <= 50 || s.Progress >= 60)
					? new(true, "體力偏低或後半段，衝刺不耗體力") : TacticDecision.Wait;
			case 2: { // 療傷 6／9／12%
				var amount = (abilityId - 3) * 3f + 3f;
				return s.Hp <= 100 - amount ? new(true, "補量不溢出") : TacticDecision.Wait;
			}
			case 3: // 復原
				if (!s.StatusKnown) return TacticDecision.Unknown;
				return s.Has(RaceStatus.Heavy | RaceStatus.Frenzied | RaceStatus.Lamed | RaceStatus.ItemSealed)
					? new(true, "身上有弱化") : TacticDecision.Wait;
			case 4: // 活力：只有解除加重時才回體力
				if (!s.StatusKnown) return TacticDecision.Unknown;
				return s.Has(RaceStatus.Heavy) ? new(true, "加重中") : TacticDecision.Wait;
			case 5: // 鎮靜：只有解除失控時才回體力
				if (!s.StatusKnown) return TacticDecision.Unknown;
				return s.Has(RaceStatus.Frenzied) ? new(true, "失控中") : TacticDecision.Wait;
			case 6: // 反射：對手要先撿到道具才有東西可反射
				return s.Progress >= 35 ? new(true, "已過前段道具箱") : TacticDecision.Wait;
			case 7: // 偷取
				return !s.HoldingItem && s.RivalAhead ? new(true, "手上沒道具且前方有對手") : TacticDecision.Wait;
			case 8: // 沉默結界
			case 9: // 震盪結界
			case 16: // 吸收結界
				if (s.RivalsNear >= 1) return new(true, "附近有對手");
				return s.Progress >= 90 ? new(true, "終盤用掉") : TacticDecision.Wait;
			case 17: // 道具變換
				return s.HoldingItem && s.ItemWaiting && s.ItemHeldSeconds >= ParadigmHoldSeconds
					? new(true, "手上道具一直等不到時機") : TacticDecision.Wait;
			case 18: // 模仿
				return s.RivalAhead ? new(true, "前方有對手") : TacticDecision.Wait;
			case 19: // 鳥羽結界
				return s.RivalsNear >= 1 ? new(true, "附近有對手") : TacticDecision.Wait;
			case 20: // 超級衝刺：持續到體力歸零，太早開＝後半段沒體力
				if (s.Hp < SuperSprintMinHp) return TacticDecision.Wait;
				if (s.Progress >= SuperSprintEarliest && s.Hp >= SuperSprintHpPerProgress * (100f - s.Progress))
					return new(true, "體力夠超級衝刺到終點");
				return s.Progress >= SuperSprintLate ? new(true, "終盤") : TacticDecision.Wait;
			default:
				return TacticDecision.Wait;
		}
	}
}

/// <summary>
/// 本場實測每 1% 路程的體力消耗，巡航與加速分開累計；<c>holding</c> 要傳遊戲實際的加速旗標，不是插件的意圖
/// （玩家自己按 W 時意圖是巡航、實際在加速，會把加速耗量算進巡航）。只算體力有在掉、沒有免耗狀態的區間；
/// 換模式、回血、讀不到時重設起點（那一段不算）。值型別、不配置。
/// 開場 <see cref="StartProgress"/>% 內不算：剛起跑速度低、巡航幾乎不掉體力（實機約 0.2），會把巡航耗量估太低而過早加速。
/// </summary>
internal struct DrainMeter {
	public const float MinSampleProgress = 8f, StartProgress = 10f;
	private float _anchorHp, _anchorProgress;
	private bool _anchored, _anchorHolding;
	public float CruiseHp, CruiseProgress, SprintHp, SprintProgress;

	public void Feed(float hp, float progress, bool holding, bool free) {
		if (hp <= 0 || progress < StartProgress || free) {
			_anchored = false;
			return;
		}
		if (!_anchored || holding != _anchorHolding || hp > _anchorHp || progress < _anchorProgress) {
			Anchor(hp, progress, holding);
			return;
		}
		var dp = progress - _anchorProgress;
		if (dp < 1f) return;
		if (holding) {
			SprintHp += _anchorHp - hp;
			SprintProgress += dp;
		} else {
			CruiseHp += _anchorHp - hp;
			CruiseProgress += dp;
		}
		Anchor(hp, progress, holding);
	}

	private void Anchor(float hp, float progress, bool holding) {
		_anchored = true;
		_anchorHp = hp;
		_anchorProgress = progress;
		_anchorHolding = holding;
	}

	// 樣本不足或實測落在合理範圍外（被污染）＝用 fallback，不夾到邊界硬用。
	public readonly float Cruise(float fallback) => InRange(CruiseHp, CruiseProgress, RaceTactics.CruiseDrainMin, RaceTactics.CruiseDrainMax, out var v) ? v : fallback;

	public readonly float Sprint(float fallback) => InRange(SprintHp, SprintProgress, RaceTactics.SprintDrainMin, RaceTactics.SprintDrainMax, out var v) ? v : fallback;

	private static bool InRange(float hp, float progress, float min, float max, out float v) {
		v = progress >= MinSampleProgress ? hp / progress : 0f;
		return progress >= MinSampleProgress && v >= min && v <= max;
	}
}
