using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using TcUiKit;
using static LatihasChocobo.Plugin;
using CSBattleChara = FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara;

namespace LatihasChocobo;

// 本檔假設與契約：
// - Draw、Framework.Update（Press）、TerritoryChanged 都在主執行緒，這裡讀 Plugin 的欄位不加鎖。
// - 每幀不配置：文字用 ImU8String 內插或逐段 Append（值型別＋字串常值或快取字串）；名字、狀態名、道具名第一次看到才查表快取。
// - 對手快照每 0.25 秒從 ObjectTable 重抄，只存 EntityId 與數值；不跨幀保存物件或指標。
// - 推算名次＝投影到內建路線中間車道比遠近，算不出顯示「?」；刻意不用賽道記憶的有序路徑（常只有半段，會把中段算成終點）。
public partial class MainWindow {
	private const int MaxRivals = RouteProjector.Capacity, MaxRivalStatus = 6;
	private const long SnapshotMs = 250, DecisionStaleMs = 500;
	private static readonly Vector4 Faded = new(0.75f, 0.75f, 0.75f, 0.7f), SelfColor = new(0.4f, 1f, 0.4f, 1f);

	private sealed class RivalRow {
		public uint Id;
		public string Name = "";
		public float Along = -1;
		public int Rank;
		public readonly uint[] Status = new uint[MaxRivalStatus];
		public int StatusCount;
	}

	// 沿線距離大的在前；投影不到（-1）自然排最後。
	private sealed class RivalOrder : IComparer<RivalRow> {
		public static readonly RivalOrder Instance = new();
		public int Compare(RivalRow? a, RivalRow? b) => b!.Along.CompareTo(a!.Along);
	}

	private static readonly RivalRow[] _rivals = NewRivalRows();
	private static readonly RouteProjector _projector = new();
	private static readonly Dictionary<uint, string> _rivalNames = new(), _statusNames = new();
	private static readonly Dictionary<int, string> _itemNames = new();
	private static readonly string[] RecentHeader = ["時間", "賽道", "名次", "完賽時間", "落後第一", "比對手中位數", "經驗"];
	private static readonly string[] ResultHeader = ["名次", "名字", "完賽時間", "落後第一"];
	private static readonly string[] RivalHeader = ["推算名次", "名字", "差距", "狀態"];
	private static long _snapAt;
	private static int _snapSerial = -1, _rivalCount, _rivalsLost, _estRank, _nearN, _aheadN, _behindN;
	private static float _selfAlong = -1;
	private static bool _aheadClose, _hasRoute;

	private static RivalRow[] NewRivalRows() {
		var a = new RivalRow[MaxRivals];
		for (var i = 0; i < a.Length; i++) a[i] = new RivalRow();
		return a;
	}

	private static void DrawRaceInfo() {
		if (!ImGui.CollapsingHeader("比賽資訊", ImGuiTreeNodeFlags.DefaultOpen)) return;
		DrawLastRace();
		DrawTally(Configuration.RunTally, true);
		DrawTally(Configuration.TotalTally, false);
		DrawRecentRaces();
		DrawLastResult();
		if (InRace()) {
			DrawLive();
			DrawDecisions();
		} else {
			ImGui.TextDisabled("推算名次、附近對手、對手狀態、外掛目前判斷：比賽中才有");
		}
		DrawJumps();
		if (ImGui.SmallButton("清除紀錄##lcResetRecords") && ImGui.GetIO().KeyCtrl) ResetRecords("按下「清除紀錄」");
		TcUi.HoverTip("按住 Ctrl 再點才會清除：跳躍校正（回出廠值）、本次與累計戰績、最近 10 場、賽道記憶、上一場結果與配速耗量。開關與按鍵設定不動。");
		ImGui.Separator();
	}

	private static void AppendRank(ref ImU8String s, int rank) {
		if (rank > 0) {
			s.AppendLiteral("第");
			s.AppendFormatted(rank);
		} else {
			s.AppendLiteral("第?");
		}
	}

	private static void AppendExp(ref ImU8String s, long exp) {
		if (exp >= 0) {
			s.AppendLiteral("+");
			s.AppendFormatted(exp);
		} else {
			s.AppendLiteral("?");
		}
	}

	private const string HoverGaps = "落後第一＝自己的完賽時間減第一名；比對手中位數＝自己減 7 隻對手完賽時間的中位數（正＝比較慢）。名次受同場對手強弱影響很大，中位數差比較看得出自己跑得好不好。";

	// ── 1 上一場 ──
	private static void DrawLastRace() {
		var history = Configuration.RaceHistory;
		if (history.Count == 0) {
			ImGui.TextUnformatted("上一場：還沒有紀錄");
			return;
		}
		var r = history[0];
		var s = new ImU8String(0, 0);
		s.AppendLiteral("上一場：");
		AppendRank(ref s, r.Rank);
		s.AppendLiteral("（");
		s.AppendLiteral(r.Time ?? "?");
		s.AppendLiteral("）");
		if (r.HasGaps) {
			s.AppendLiteral("　比對手中位數 ");
			s.AppendFormatted(r.VsMedian, "+0.00;-0.00;0.00");
			s.AppendLiteral(" 秒");
		}
		s.AppendLiteral("　經驗 ");
		AppendExp(ref s, r.Exp);
		s.AppendLiteral("　");
		s.AppendLiteral(RaceStats.TrackName(r.Territory));
		ImGui.TextUnformatted(s);
		if (!TcUi.Hovered()) return;
		using var tip = TcUi.BeginTooltip();
		ImGui.Text($"{r.WhenLabel()} 離開賽道時記錄。");
		ImGui.TextUnformatted("名次與完賽時間取自結果視窗（沒看到結果視窗＝「?」）；經驗取自遊戲的競賽經驗值，讀不到時用結果視窗的兩行經驗值相加。");
		ImGui.TextUnformatted(HoverGaps);
	}

	// ── 2 戰績 ──
	private static void DrawTally(RaceTally t, bool run) {
		var s = new ImU8String(0, 0);
		s.AppendLiteral(run ? "本次" : "累計");
		if (t.Since <= 0) {
			s.AppendLiteral("：還沒按過「開始」");
			ImGui.TextUnformatted(s);
			if (run) TcUi.HoverTip("本次＝按「開始」到按「停止」之間的場次；重新載入插件或重開遊戲不會中斷，按「停止」後下一次「開始」才重算。");
			return;
		}
		s.AppendLiteral("（");
		s.AppendLiteral(t.SinceLabel());
		s.AppendLiteral(" 起");
		if (run && t.Ended) s.AppendLiteral("，已停止");
		s.AppendLiteral("）：");
		s.AppendFormatted(t.Races);
		s.AppendLiteral(" 場　平均");
		var avg = t.AverageRank();
		if (avg > 0) {
			s.AppendLiteral("第 ");
			s.AppendFormatted(avg, "F2");
			s.AppendLiteral(" 名");
		} else {
			s.AppendLiteral("名次 ?");
		}
		s.AppendLiteral("　經驗 ");
		AppendExp(ref s, t.ExpRaces > 0 || t.Races == 0 ? t.Exp : -1);
		ImGui.TextUnformatted(s);
		if (TcUi.Hovered()) {
			using var tip = TcUi.BeginTooltip();
			ImGui.TextUnformatted(run
				? "本次＝按「開始」到按「停止」之間的場次；重新載入插件或重開遊戲不會中斷，按「停止」後下一次「開始」才重算。沒按「開始」時手動跑的場次只算進累計。"
				: "累計＝所有離開賽道時記到的場次（含手動跑的），直到按「重設」。");
			ImGui.Text($"名次讀得到 {t.KnownRanks()} 場、經驗讀得到 {t.ExpRaces} 場；讀不到的不算進平均與經驗。");
		}
		ImGui.SameLine();
		if (ImGui.SmallButton(run ? "重設##lcRunTally" : "重設##lcTotalTally") && ImGui.GetIO().KeyCtrl) {
			t.Reset(DateTimeOffset.Now.ToUnixTimeSeconds());
			if (run) t.Ended = !SessionActive;
			Configuration.Save();
		}
		TcUi.HoverTip("按住 Ctrl 再點才會清除（設定檔裡的這份戰績一起清掉，最近 10 場不動）。");

		var c = new ImU8String(0, 0);
		c.AppendLiteral("　");
		for (var i = 0; i < t.RankCounts.Length; i++) {
			c.AppendLiteral(i == 0 ? "第" : "　第");
			c.AppendFormatted(i + 1);
			c.AppendLiteral("×");
			c.AppendFormatted(t.RankCounts[i]);
		}
		var unknown = t.Races - t.KnownRanks();
		if (unknown > 0) {
			c.AppendLiteral("　名次不明 ");
			c.AppendFormatted(unknown);
		}
		ImGui.TextDisabled(c);
	}

	// ── 3 最近 10 場 ──
	private static void DrawRecentRaces() {
		var history = Configuration.RaceHistory;
		if (!ImGui.TreeNodeEx("lcRecent", ImGuiTreeNodeFlags.None, $"最近 {history.Count} 場")) return;
		if (history.Count == 0) {
			ImGui.TextDisabled("還沒有紀錄");
		} else if (ImGui.BeginTable("lcRecentTable", RecentHeader.Length, ImGuiTableFlag)) {
			foreach (var h in RecentHeader) ImGui.TableSetupColumn(h, ImGuiTableColumnFlags.WidthStretch);
			ImGui.TableHeadersRow();
			foreach (var r in history) {
				ImGui.TableNextRow();
				ImGui.TableSetColumnIndex(0); ImGui.TextUnformatted(r.WhenLabel());
				ImGui.TableSetColumnIndex(1); ImGui.TextUnformatted(RaceStats.TrackName(r.Territory));
				ImGui.TableSetColumnIndex(2);
				if (r.Rank > 0) ImGui.Text($"第{r.Rank}"); else ImGui.TextDisabled("?");
				ImGui.TableSetColumnIndex(3); ImGui.TextUnformatted(r.Time ?? "?");
				ImGui.TableSetColumnIndex(4);
				if (r.HasGaps) ImGui.Text($"{r.BehindFirst:F2}"); else ImGui.TextDisabled("?");
				ImGui.TableSetColumnIndex(5);
				if (r.HasGaps) ImGui.Text($"{r.VsMedian:+0.00;-0.00;0.00}"); else ImGui.TextDisabled("?");
				ImGui.TableSetColumnIndex(6);
				if (r.Exp >= 0) ImGui.Text($"+{r.Exp}"); else ImGui.TextDisabled("?");
			}
			ImGui.EndTable();
			ImGui.TextDisabled("秒數：正＝比較慢");
			TcUi.HoverTip(HoverGaps);
		}
		ImGui.TreePop();
	}

	// ── 6 上一場 8 名完整結果 ──
	private static void DrawLastResult() {
		if (!ImGui.TreeNodeEx("lcLastResult", ImGuiTreeNodeFlags.None, "上一場完整結果")) return;
		if (!LastResultTableValid) {
			ImGui.TextDisabled(LastResultSeen ? "結果視窗的版面對不上，讀不出 8 名（名次與時間照舊記在最近紀錄）" : "這次載入插件後還沒看到結果視窗");
		} else if (ImGui.BeginTable("lcResultTable", ResultHeader.Length, ImGuiTableFlag)) {
			foreach (var h in ResultHeader) ImGui.TableSetupColumn(h, ImGuiTableColumnFlags.WidthStretch);
			ImGui.TableHeadersRow();
			var first = LastResultTable[0].Seconds;
			foreach (var e in LastResultTable) {
				ImGui.TableNextRow();
				if (e.Self) ImGui.PushStyleColor(ImGuiCol.Text, SelfColor);
				ImGui.TableSetColumnIndex(0); ImGui.Text($"第{e.Rank}");
				ImGui.TableSetColumnIndex(1); ImGui.TextUnformatted(string.IsNullOrEmpty(e.Name) ? "?" : e.Name);
				ImGui.TableSetColumnIndex(2); ImGui.TextUnformatted(e.Time ?? "?");
				ImGui.TableSetColumnIndex(3);
				if (e.Rank == 1) ImGui.TextUnformatted("—");
				else if (e.Seconds >= 0 && first >= 0) ImGui.Text($"+{e.Seconds - first:F2} 秒");
				else ImGui.TextUnformatted("?");
				if (e.Self) ImGui.PopStyleColor();
			}
			ImGui.EndTable();
			var rec = LastResultRecord;
			if (rec is { HasGaps: true })
				ImGui.Text($"{RaceStats.TrackName(LastResultTerritory)}；自己（綠色）比對手中位數 {rec.VsMedian:+0.00;-0.00;0.00} 秒");
			else
				ImGui.TextDisabled($"{RaceStats.TrackName(LastResultTerritory)}；綠色＝自己");
			TcUi.HoverTip(HoverGaps);
		}
		ImGui.TreePop();
	}

	// ── 4／5／7 比賽中：推算名次、附近對手、對手狀態 ──
	private static void DrawLive() {
		var player = ObjectTable.LocalPlayer;
		if (player == null) return;
		var now = Environment.TickCount64;
		if (_snapSerial != RaceSerial || now - _snapAt >= SnapshotMs) {
			_snapAt = now;
			TakeSnapshot(player);
		}

		var s = new ImU8String(0, 0);
		s.AppendLiteral("推算名次：");
		if (_estRank > 0) {
			s.AppendLiteral("第");
			s.AppendFormatted(_estRank);
			s.AppendLiteral("／");
			s.AppendFormatted(_rivalCount + 1);
			if (_rivalsLost > 0) {
				s.AppendLiteral("（");
				s.AppendFormatted(_rivalsLost);
				s.AppendLiteral(" 隻對手算不出）");
			}
		} else {
			s.AppendLiteral("?");
		}
		ImGui.TextColored(Faded, s);
		if (TcUi.Hovered()) {
			using var tip = TcUi.BeginTooltip();
			ImGui.TextUnformatted("推算：自己和每隻對手投影到內建賽道路線的中間車道，比誰沿路線跑得遠；彎道內外側會差幾米，接近時可能前後顛倒。每 0.25 秒更新，準的名次以賽後結果視窗為準。");
			if (!_hasRoute) ImGui.TextUnformatted("這條賽道沒有內建路線（或路線檔讀不到），算不出。");
			else if (_estRank <= 0) ImGui.TextUnformatted("自己目前投影不到路線上（離路線太遠），算不出。");
		}

		var near = new ImU8String(0, 0);
		near.AppendLiteral("附近對手：10 米內 ");
		near.AppendFormatted(_nearN);
		near.AppendLiteral("　前方 60 米內 ");
		near.AppendFormatted(_aheadN);
		near.AppendLiteral("　後方 20 米內 ");
		near.AppendFormatted(_behindN);
		near.AppendLiteral(_aheadClose ? "　正前方緊貼：有" : "　正前方緊貼：無");
		ImGui.TextUnformatted(near);
		TcUi.HoverTip("前後以自己面向判斷，距離與道具／技能時機用的是同一套（附近 10 米、前方 60 米、後方 20 米；正前方 8 米內且左右 2.5 米內＝緊貼）。");

		if (!ImGui.TreeNodeEx("lcRivals", ImGuiTreeNodeFlags.DefaultOpen, $"對手（{_rivalCount}）")) return;
		if (_rivalCount == 0) {
			ImGui.TextDisabled("附近沒有看到對手");
		} else if (ImGui.BeginTable("lcRivalTable", RivalHeader.Length, ImGuiTableFlag)) {
			foreach (var h in RivalHeader) ImGui.TableSetupColumn(h, ImGuiTableColumnFlags.WidthStretch);
			ImGui.TableHeadersRow();
			for (var i = 0; i < _rivalCount; i++) {
				var r = _rivals[i];
				ImGui.TableNextRow();
				ImGui.TableSetColumnIndex(0);
				if (r.Rank > 0) ImGui.TextColored(Faded, $"第{r.Rank}"); else ImGui.TextDisabled("?");
				ImGui.TableSetColumnIndex(1); ImGui.TextUnformatted(r.Name);
				ImGui.TableSetColumnIndex(2);
				if (r.Along >= 0 && _selfAlong >= 0) ImGui.TextColored(Faded, $"{r.Along - _selfAlong:+0;-0;0} 米"); else ImGui.TextDisabled("?");
				ImGui.TableSetColumnIndex(3);
				if (r.StatusCount == 0) ImGui.TextDisabled("—");
				for (var k = 0; k < r.StatusCount; k++) {
					if (k > 0) ImGui.SameLine();
					ImGui.TextUnformatted(StatusName(r.Status[k]));
				}
			}
			ImGui.EndTable();
			ImGui.TextDisabled("差距：正＝在你前面幾米（沿路線推算）");
		}
		ImGui.TreePop();
	}

	private static unsafe void TakeSnapshot(IGameObject player) {
		if (_snapSerial != RaceSerial) {
			_snapSerial = RaceSerial;
			var lane = RouteMidLane(ClientState.TerritoryType);
			_hasRoute = lane != null;
			_projector.Reset(lane);
			_rivalNames.Clear();
		}
		_projector.BeginPass();
		var me = player.Position;
		var self = player.EntityId;
		var points = _projector.PointCount;
		// 進度讀得到就在對應那一段找；讀不到（手動跑）找整條，靠高低差懲罰分開交叉的上下層。
		var hint = RaceProgressPct >= 0 && points > 0 ? (int)(RaceProgressPct / 100f * (points - 1)) : -1;
		_selfAlong = _projector.Project(self, me, hint, hint >= 0 ? 15 : 100, out var selfIdx);
		var rivalHint = selfIdx >= 0 ? selfIdx : hint;
		var fwd = new Vector2(MathF.Sin(player.Rotation), MathF.Cos(player.Rotation));
		_rivalCount = _rivalsLost = _nearN = _aheadN = _behindN = 0;
		_aheadClose = false;
		foreach (var obj in ObjectTable) {
			if (obj.ObjectKind != ObjectKind.BattleNpc || obj.BaseId != 3705) continue;
			var pos = obj.Position;
			var rel = new Vector2(pos.X - me.X, pos.Z - me.Z);
			var dist = rel.Length();
			// 自己騎的那隻：與 Plugin.ScanRaceObjects 同一套排除。
			if (dist < 0.5f || self != 0 && obj.OwnerId == self) continue;
			var ahead = Vector2.Dot(fwd, rel);
			var lateral = MathF.Abs(fwd.X * rel.Y - fwd.Y * rel.X);
			if (dist <= RaceTactics.NearRange) _nearN++;
			if (ahead > 0 && dist <= RaceTactics.AheadRange) _aheadN++;
			if (ahead < 0 && dist <= RaceTactics.BehindRange) _behindN++;
			if (ahead > 0 && ahead <= RaceTactics.AheadCloseRange && lateral <= RaceTactics.AheadCloseLateral) _aheadClose = true;
			if (_rivalCount >= MaxRivals) continue;
			var row = _rivals[_rivalCount++];
			row.Id = obj.EntityId;
			row.Name = RivalName(obj);
			row.Along = _projector.Project(row.Id, pos, rivalHint, rivalHint >= 0 ? 30 : 100, out _);
			if (row.Along < 0) _rivalsLost++;
			row.StatusCount = 0;
			var addr = obj.Address;
			if (obj is not IBattleChara || addr == nint.Zero) continue;
			foreach (ref readonly var st in ((CSBattleChara*)addr)->StatusManager.Status) {
				if (st.StatusId == 0) continue;
				if (row.StatusCount >= MaxRivalStatus) break;
				row.Status[row.StatusCount++] = st.StatusId;
			}
		}
		Array.Sort(_rivals, 0, _rivalCount, RivalOrder.Instance);
		_estRank = _selfAlong >= 0 ? 1 : 0;
		for (var i = 0; i < _rivalCount; i++) {
			var r = _rivals[i];
			if (r.Along < 0) {
				r.Rank = 0;
				continue;
			}
			if (_selfAlong >= 0 && r.Along > _selfAlong) _estRank++;
			r.Rank = i + 1 + (_selfAlong >= 0 && _selfAlong >= r.Along ? 1 : 0);
		}
	}

	private static string RivalName(IGameObject obj) {
		var id = obj.EntityId;
		if (_rivalNames.TryGetValue(id, out var name)) return name;
		name = obj.Name.TextValue;
		if (string.IsNullOrEmpty(name)) name = "?";
		_rivalNames[id] = name;
		return name;
	}

	private static string StatusName(uint id) {
		if (_statusNames.TryGetValue(id, out var name)) return name;
		var text = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>().GetRowOrDefault(id)?.Name.ExtractText();
		// 表還沒載好時查不到是暫時的，不進快取。
		if (string.IsNullOrEmpty(text)) return "?";
		_statusNames[id] = text;
		return text;
	}

	private static string RaceItemName(int id) {
		if (_itemNames.TryGetValue(id, out var name)) return name;
		var text = DataManager.GetExcelSheet<Lumina.Excel.Sheets.ChocoboRaceItem>().GetRowOrDefault((uint)id)?.Name.ExtractText();
		if (string.IsNullOrEmpty(text)) return "?";
		_itemNames[id] = text;
		return text;
	}

	// ── 8 外掛目前判斷 ──
	private static void DrawDecisions() {
		if (!Configuration.Enabled || !SessionActive || !isRunning) {
			ImGui.TextDisabled("外掛目前判斷：自動操作沒在跑（按「開始」後才有）");
			return;
		}
		var now = Environment.TickCount64;
		if (!Configuration.SmartPacing) {
			ImGui.TextDisabled("配速：舊做法（看超速圖示放開加速）");
		} else if (now - LastPaceAt > DecisionStaleMs) {
			ImGui.TextDisabled("配速：?");
			TcUi.HoverTip("這一刻沒有在判斷配速：遊戲視窗在背景且加速沒有直送，或還沒開跑。");
		} else {
			var d = LastPaceDecision;
			if (d.Fallback) ImGui.TextUnformatted("配速：照舊做法（體力或進度還沒讀到）");
			else ImGui.Text($"配速：{(d.Use ? "加速" : "巡航")}（{d.Reason}）");
		}

		if (!Configuration.SmartItemSkill) {
			ImGui.TextDisabled("道具／技能：舊做法（道具拿到就用、技能 2 每 20 秒）");
			return;
		}
		if (now - LastSituationAt > DecisionStaleMs) {
			ImGui.TextDisabled("道具／技能：?");
			TcUi.HoverTip("這一刻沒有在判斷道具與技能：體力還沒讀到，或還沒開跑。");
			return;
		}
		var s = LastSituation;
		var item = new ImU8String(0, 0);
		item.AppendLiteral("道具：");
		if (SlotItem < 0) {
			item.AppendLiteral("認不出（照舊做法）");
		} else if (SlotItem == 0) {
			item.AppendLiteral("沒有");
		} else {
			item.AppendLiteral(RaceItemName(SlotItem));
			if (s.Has(RaceStatus.ItemSealed)) {
				item.AppendLiteral("　道具封印中");
			} else if (LastItemDecision.Use) {
				item.AppendLiteral("　這一刻要用（");
				item.AppendLiteral(LastItemDecision.Reason);
				item.AppendLiteral("）");
			} else {
				item.AppendLiteral("　等「");
				item.AppendLiteral(RaceTactics.ItemWaitFor(SlotItem, s));
				item.AppendLiteral("」");
			}
			if (!Configuration.AutoUseItem) item.AppendLiteral("（自動使用道具關著）");
		}
		ImGui.TextUnformatted(item);
		TcUi.HoverTip("沒等到時機也會用掉：進度 95% 以上、前方路線上有道具箱、持有超過 30 秒（治療劑、體力之藥、體力互換除外，留著等時機）。");

		for (var idx = 0; idx < 2; idx++) {
			var id = idx == 0 ? SlotAbility2 : SlotAbility3;
			var a = new ImU8String(0, 0);
			a.AppendLiteral(idx == 0 ? "技能 2：" : "技能 3：");
			if (id <= 0) {
				a.AppendLiteral(idx == 0 ? "認不出" : "沒有或認不出");
			} else {
				a.AppendLiteral(AbilityInfo((byte)id).Short);
				if (!RaceTactics.IsActiveAbility(id)) a.AppendLiteral("　被動能力（不用按）");
				else if (!LastAbilityReady[idx]) a.AppendLiteral("　已用掉");
				else if (s.Has(RaceStatus.Silenced)) a.AppendLiteral("　能力封印中");
				else if (s.Progress <= 5) a.AppendLiteral("　等「進度過 5%」");
				else {
					a.AppendLiteral("　等「");
					a.AppendLiteral(RaceTactics.AbilityWaitFor(id));
					a.AppendLiteral("」");
				}
			}
			ImGui.TextUnformatted(a);
		}
	}

	// ── 9 跳躍 ──
	private static void DrawJumps() {
		var jumps = _raceJumps[0] + _raceJumps[1];
		var lifted = _raceJumpsLifted[0] + _raceJumpsLifted[1];
		ImGui.TextDisabled($"跳躍校正：最高點 {Configuration.JumpPeakTime:F2} 秒、高 {Configuration.JumpPeakHeight:F1} 米　本場起跳 {jumps} 次、離地 {lifted} 次");
		if (!TcUi.Hovered()) return;
		using var tip = TcUi.BeginTooltip();
		ImGui.TextUnformatted("按下跳躍到最高點的秒數與高度，每次真的跳起來都自動校正（離開賽道時存檔），用來算提早多遠起跳。起跳／離地次數離開賽道時歸零。");
		ImGui.Text($"直送 {_raceJumps[0]} 次（離地 {_raceJumpsLifted[0]}）、送鍵 {_raceJumps[1]} 次（離地 {_raceJumpsLifted[1]}）");
	}
}
