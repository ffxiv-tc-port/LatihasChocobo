using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Windowing;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using static LatihasChocobo.Plugin;
using TcUiKit;

namespace LatihasChocobo;

[SuppressMessage("ReSharper", "InconsistentNaming")]
[SuppressMessage("ReSharper", "InvertIf")]
[SuppressMessage("ReSharper", "SpecifyACultureInStringConversionExplicitly")]
public partial class MainWindow() : Window("Chocobo=>CCB?", ImGuiWindowFlags.None, false) {
	private const ImGuiTableFlags ImGuiTableFlag = ImGuiTableFlags.Borders | ImGuiTableFlags.Resizable | ImGuiTableFlags.RowBg;

	private static readonly Vector4 green = new(0, 1, 0, 1),
		red = new(1, 0, 0, 1);

	private static ushort _mapTerritory = 389;

	// Draw 每幀重用的暫存（只在主執行緒用）：避免每幀 LINQ／陣列／字串配置。
	private static readonly List<(uint BaseId, Vector3 Position)> _liveBuf = new(64);
	private static readonly List<IGameObject> _eventBuf = new(64), _nearBuf = new(128);
	private static float[] _distBuf = new float[256];
	private static readonly Dictionary<ObjectKind, string> _kindNames = new();
	private static readonly Dictionary<ulong, (uint BaseId, string Name)> _nameCache = new();
	private static readonly string[] EventHeader = ["狀態", "X", "Y", "Z", "距離", "DataId", "名稱"];
	private static readonly string[] TrackObjHeader = ["DataId", "名稱", "次數", "確認"];
	private static readonly string[] NearHeader = ["種類", "DataId", "距", "X", "Y", "Z", "標記", "名稱"];
	private static readonly ushort[] Territories = [389, 390, 391];

	private static void DrawRouteMap(ushort territory) {
		var data = TrackMemory.GetData(territory);
		var canvasSize = new Vector2(ImGui.GetContentRegionAvail().X, 340);
		var canvasPos = ImGui.GetCursorScreenPos();
		var dl = ImGui.GetWindowDrawList();
		dl.AddRectFilled(canvasPos, canvasPos + canvasSize, ImGui.ColorConvertFloat4ToU32(new Vector4(0.07f, 0.07f, 0.07f, 1f)));
		dl.AddRect(canvasPos, canvasPos + canvasSize, ImGui.ColorConvertFloat4ToU32(new Vector4(0.35f, 0.35f, 0.35f, 1f)));
		ImGui.Dummy(canvasSize);

		if (data == null || (data.Waypoints.Count == 0 && data.Objects.Count == 0)) {
			dl.AddText(canvasPos + new Vector2(10, 10), ImGui.ColorConvertFloat4ToU32(new Vector4(0.5f, 0.5f, 0.5f, 1f)), "無資料");
			return;
		}

		var player = ObjectTable.LocalPlayer;
		var minX = float.MaxValue; var maxX = float.MinValue;
		var minZ = float.MaxValue; var maxZ = float.MinValue;
		void Extend(float x, float z) {
			if (x < minX) minX = x;
			if (x > maxX) maxX = x;
			if (z < minZ) minZ = z;
			if (z > maxZ) maxZ = z;
		}
		foreach (var w in data.Waypoints) Extend(w.X, w.Z);
		foreach (var o in data.Objects) Extend(o.X, o.Z);
		if (player != null && ClientState.TerritoryType == territory) {
			var playerPos = player.Position;
			Extend(playerPos.X, playerPos.Z);
		}

		const float pad = 16f;
		// 地圖旋轉 90° 逆時針：Z 軸反轉 → 水平（canvasX），X 軸 → 垂直（canvasY）
		var rangeH = Math.Max(maxZ - minZ, 1f);
		var rangeV = Math.Max(maxX - minX, 1f);
		var scale = Math.Min((canvasSize.X - pad * 2) / rangeH, (canvasSize.Y - pad * 2) / rangeV);
		var offX = canvasPos.X + (canvasSize.X - rangeH * scale) / 2f;
		var offY = canvasPos.Y + (canvasSize.Y - rangeV * scale) / 2f;
		// world (wx, wz) → canvas: maxZ-Z→X，X→Y
		Vector2 W2C(float wx, float wz) => new(offX + (maxZ - wz) * scale, offY + (wx - minX) * scale);

		// ── 賽道路線：使用 TrackMemory 有序路徑快取 ──
		var orderedPath = TrackMemory.GetOrderedPath(territory);
		if (orderedPath.Count >= 2) {
			var pathCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.3f, 0.6f, 1f, 0.55f));
			var halfTrack = Math.Max(2f, 4f * scale); // ~賽道半寬對應像素
			// 畫賽道帶狀色塊（每段路點間填充四邊形）
			var bandCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.2f, 0.4f, 0.7f, 0.18f));
			for (var i = 0; i < orderedPath.Count - 1; i++) {
				var a = orderedPath[i]; var b = orderedPath[i + 1];
				var pa = W2C(a.X, a.Z); var pb = W2C(b.X, b.Z);
				// 賽道寬度方向（右垂直 world(cos,−sin) → canvas(sin,cos) after 90°CCW）
				var perpA = new Vector2(MathF.Sin(a.Rotation), MathF.Cos(a.Rotation)) * halfTrack;
				var perpB = new Vector2(MathF.Sin(b.Rotation), MathF.Cos(b.Rotation)) * halfTrack;
				dl.AddQuadFilled(pa - perpA, pa + perpA, pb + perpB, pb - perpB, bandCol);
				dl.AddLine(pa, pb, pathCol, 1.5f);
			}
		}

		// ── 邊界線 ──
		var leftBoundary = TrackMemory.GetBoundaryPath(territory, true);
		var rightBoundary = TrackMemory.GetBoundaryPath(territory, false);
		var leftCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.2f, 0.9f, 0.9f, 0.7f));
		var rightCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 0.5f, 0.1f, 0.7f));
		for (var i = 0; i < leftBoundary.Count - 1; i++)
			dl.AddLine(W2C(leftBoundary[i].X, leftBoundary[i].Z), W2C(leftBoundary[i+1].X, leftBoundary[i+1].Z), leftCol, 1.5f);
		for (var i = 0; i < rightBoundary.Count - 1; i++)
			dl.AddLine(W2C(rightBoundary[i].X, rightBoundary[i].Z), W2C(rightBoundary[i+1].X, rightBoundary[i+1].Z), rightCol, 1.5f);

		// ── 未確認路點（暗色小點）──
		foreach (var w in data.Waypoints) {
			if (w.SeenCount >= TrackMemory.ConfirmCount) continue;
			dl.AddCircleFilled(W2C(w.X, w.Z), 1.5f, ImGui.ColorConvertFloat4ToU32(new Vector4(0.3f, 0.3f, 0.3f, 0.5f)));
		}
		// ── 確認路點（綠點）──
		foreach (var w in data.Waypoints) {
			if (w.SeenCount < TrackMemory.ConfirmCount) continue;
			dl.AddCircleFilled(W2C(w.X, w.Z), 2.5f, ImGui.ColorConvertFloat4ToU32(new Vector4(0.2f, 0.85f, 0.2f, 0.9f)));
		}

		// ── 物件（含確認外圈）──
		// 目前賽道上實際偵測到的物件集合，用於判斷是否需要降亮
		_liveBuf.Clear();
		if (ClientState.TerritoryType == territory)
			foreach (var obj in ObjectTable)
				if ((obj.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventObj
				     || obj.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.BattleNpc)
				    && (BadObjectType.ContainsKey(obj.BaseId) || GoodObjectType.ContainsKey(obj.BaseId)))
					_liveBuf.Add((obj.BaseId, obj.Position));
		foreach (var o in data.Objects) {
			var p = W2C(o.X, o.Z);
			var isLive = false;
			foreach (var l in _liveBuf)
				if (l.BaseId == o.DataId && Vector3.Distance(l.Position, o.Position) < 8f) { isLive = true; break; }
			var alpha = isLive ? 1f : 0.3f;
			Vector4 col4 = BadObjectType.ContainsKey(o.DataId)
				? new Vector4(1f, 0.25f, 0.25f, alpha)
				: GoodObjectType.ContainsKey(o.DataId)
					? new Vector4(1f, 0.9f, 0.1f, alpha)
					: new Vector4(0.6f, 0.6f, 0.6f, alpha);
			var col = ImGui.ColorConvertFloat4ToU32(col4);
			dl.AddCircleFilled(p, 4.5f, col);
			if (o.SeenCount >= TrackMemory.ConfirmCount) dl.AddCircle(p, 7f, col, 12, 1.5f);
		}

		// ── 玩家（白點＋黃色方向箭頭）──
		if (player != null && ClientState.TerritoryType == territory) {
			var pp = W2C(player.Position.X, player.Position.Z);
			dl.AddCircleFilled(pp, 5f, ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f)));
			var rot = player.Rotation;
			// world forward (sin,cos) → canvas (−cos,sin) after 90°CCW
			var tip = pp + new Vector2(-MathF.Cos(rot), MathF.Sin(rot)) * 14f;
			dl.AddLine(pp, tip, ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 0.1f, 1f)), 2.5f);
		}

		// ── 敵人（紫色，僅當前賽道）──
		if (ClientState.TerritoryType == territory) {
			var enemyCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.75f, 0.3f, 1f, 1f));
			foreach (var obj in ObjectTable) {
				if (obj.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.BattleNpc || obj.BaseId != 3705) continue;
				var ep = W2C(obj.Position.X, obj.Position.Z);
				dl.AddCircleFilled(ep, 4f, enemyCol);
				var eRot = obj.Rotation;
				var eTip = ep + new Vector2(-MathF.Cos(eRot), MathF.Sin(eRot)) * 10f;
				dl.AddLine(ep, eTip, enemyCol, 1.5f);
			}
		}
	}


	private static void DrawElevationProfile(ushort territory) {
		var path = TrackMemory.GetOrderedPath(territory);
		if (path.Count < 2) return;
		var data = TrackMemory.GetData(territory);

		const float h = 70f;
		var canvasSize = new Vector2(ImGui.GetContentRegionAvail().X, h);
		var canvasPos = ImGui.GetCursorScreenPos();
		var dl = ImGui.GetWindowDrawList();
		dl.AddRectFilled(canvasPos, canvasPos + canvasSize, ImGui.ColorConvertFloat4ToU32(new Vector4(0.05f, 0.05f, 0.05f, 1f)));
		dl.AddRect(canvasPos, canvasPos + canvasSize, ImGui.ColorConvertFloat4ToU32(new Vector4(0.25f, 0.25f, 0.25f, 1f)));
		ImGui.Dummy(canvasSize);

		var minY = float.MaxValue;
		var maxY = float.MinValue;
		foreach (var w in path) {
			if (w.Y < minY) minY = w.Y;
			if (w.Y > maxY) maxY = w.Y;
		}
		var rangeY = Math.Max(maxY - minY, 1f);

		if (_distBuf.Length < path.Count) _distBuf = new float[path.Count];
		var dists = _distBuf;
		dists[0] = 0f;
		for (var i = 1; i < path.Count; i++)
			dists[i] = dists[i - 1] + Vector3.Distance(path[i - 1].Position, path[i].Position);
		var totalDist = dists[path.Count - 1];
		if (totalDist < 1f) return;

		const float pad = 4f;
		float PX(float d) => canvasPos.X + pad + (d / totalDist) * (canvasSize.X - pad * 2);
		float PY(float y) => canvasPos.Y + h - pad - ((y - minY) / rangeY) * (h - pad * 2);

		var lineCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.4f, 0.8f, 0.4f, 0.9f));
		for (var i = 0; i < path.Count - 1; i++)
			dl.AddLine(new Vector2(PX(dists[i]), PY(path[i].Y)), new Vector2(PX(dists[i + 1]), PY(path[i + 1].Y)), lineCol, 1.5f);

		if (data != null) {
			foreach (var o in data.Objects) {
				if (o.SeenCount < TrackMemory.ConfirmCount || !BadObjectType.ContainsKey(o.DataId)) continue;
				var nearestDist = dists[0];
			var minD = float.MaxValue;
				for (var i = 0; i < path.Count; i++) {
					var d = Vector2.Distance(new Vector2(o.X, o.Z), new Vector2(path[i].X, path[i].Z));
					if (d < minD) { minD = d; nearestDist = dists[i]; }
				}
				var trapCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 0.3f, 0.3f, 0.9f));
				var tx = PX(nearestDist);
				dl.AddLine(new Vector2(tx, canvasPos.Y + pad), new Vector2(tx, canvasPos.Y + h - pad), trapCol, 1f);
				dl.AddCircleFilled(new Vector2(tx, PY(o.Y)), 3f, trapCol);
			}
		}

		var player = ObjectTable.LocalPlayer;
		if (player != null && ClientState.TerritoryType == territory) {
			var pp2 = new Vector2(player.Position.X, player.Position.Z);
			var nearIdx = 0; var nearD2 = float.MaxValue;
			for (var i = 0; i < path.Count; i++) {
				var d = Vector2.Distance(pp2, new Vector2(path[i].X, path[i].Z));
				if (d < nearD2) { nearD2 = d; nearIdx = i; }
			}
			var px = PX(dists[nearIdx]);
			dl.AddLine(new Vector2(px, canvasPos.Y + pad), new Vector2(px, canvasPos.Y + h - pad),
				ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 0.2f, 0.8f)), 1.5f);
			dl.AddCircleFilled(new Vector2(px, PY(player.Position.Y)), 4f,
				ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f)));
		}
	}

	// 競賽能力名稱直接查遊戲自己的 ChocoboRaceAbility 表（row id 就是 CS 給的能力 id），畫面上的字才跟遊戲內逐字對得起來。
	// 列上用精簡名、全稱與官方效果說明（Description）放 tooltip：很多能力帶「陸行鳥」前綴，在這裡每一列都是重複資訊。
	// 精簡名＝官方名**機械地**去掉這個前綴（不自創縮寫、不動其餘任何一個字）。
	// ⚠️「未知(0x..)」不參與精簡：那是「不知道」本身，必須原樣留在列上看得見。
	private static readonly Dictionary<byte, (string Short, string Full, string Desc)> _abilityNameCache = new();
	private const string AbilityNamePrefix = "陸行鳥";

	private static (string Short, string Full, string Desc) AbilityInfo(byte id) {
		if (id == 0) return ("無", "無", string.Empty);
		if (_abilityNameCache.TryGetValue(id, out var cached)) return cached;
		var row = DataManager.GetExcelSheet<Lumina.Excel.Sheets.ChocoboRaceAbility>().GetRowOrDefault(id);
		var full = row?.Name.ExtractText();
		// 查不到就沿用原本的「未知(0x..)」——「不知道」本身要在列上看得見，不要畫成空字串。
		// 失敗**不進快取**：表還沒載好時查不到是暫時的，快取起來會永久卡住。
		if (string.IsNullOrEmpty(full)) {
			var unknown = $"未知(0x{id:X2})";
			return (unknown, unknown, string.Empty);
		}
		var shortName = full.Length > AbilityNamePrefix.Length
		             && full.StartsWith(AbilityNamePrefix, StringComparison.Ordinal)
			? full[AbilityNamePrefix.Length..]
			: full;
		var info = (shortName, full, row?.Description.ExtractText() ?? string.Empty);
		_abilityNameCache[id] = info;
		return info;
	}

	/// <summary>
	/// 畫一個能力欄位：列上是精簡名，hover 才展開全稱與官方效果說明。
	/// </summary>
	private static void DrawAbility(string label, byte id) {
		var (shortName, full, desc) = AbilityInfo(id);
		ImGui.TextUnformatted($"{label}:{shortName}");
		if (!ImGui.IsItemHovered()) return;
		ImGui.BeginTooltip();
		ImGui.TextUnformatted(full);
		if (!string.IsNullOrEmpty(desc)) {
			ImGui.Separator();
			ImGui.TextUnformatted(desc);
		}
		ImGui.EndTooltip();
	}

	private static void NewTab(string tabname, Action act) {
		if (ImGui.BeginTabItem(tabname)) {
			act();
			ImGui.EndTabItem();
		}
	}

	// 只畫表頭；列由呼叫端逐格寫，不先組成字串陣列。回 true 時呼叫端要負責 EndTable。
	private static bool BeginObjTable(string[] header) {
		if (!ImGui.BeginTable("Table", header.Length, ImGuiTableFlag)) return false;
		foreach (var item in header) ImGui.TableSetupColumn(item, ImGuiTableColumnFlags.WidthStretch);
		ImGui.TableHeadersRow();
		return true;
	}

	private static string DirectionName(Direction d) => d switch {
		Direction.Left => "Left",
		Direction.Right => "Right",
		Direction.Front => "Front",
		Direction.FrontUp => "FrontUp",
		Direction.InValid => "InValid",
		_ => d.ToString(),
	};

	private static string KindName(ObjectKind kind) {
		if (_kindNames.TryGetValue(kind, out var s)) return s;
		return _kindNames[kind] = kind.ToString();
	}

	// 物件名字要解 SeString（每次數百 bytes）；同一個物件名字不會變，以 GameObjectId＋BaseId 為鍵快取。
	private static string NameOf(IGameObject obj) {
		var id = obj.GameObjectId;
		var baseId = obj.BaseId;
		if (_nameCache.TryGetValue(id, out var c) && c.BaseId == baseId) return c.Name;
		var name = obj.Name.ToString();
		if (_nameCache.Count >= 2048) _nameCache.Clear();
		_nameCache[id] = (baseId, name);
		return name;
	}

	[SuppressMessage("ReSharper", "ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator")]
	public override unsafe void Draw() {
		if (ObjectTable.LocalPlayer is null) return;
		if (ImGui.BeginTabBar("tab")) {
			NewTab("賽鳥", () => {
				if (ImGui.Checkbox("啟用", ref Configuration.Enabled)) {
					Configuration.Save();
					if (!Configuration.Enabled) StopSession("取消「啟用」");
					else ClearStopLatch("重新勾選「啟用」");
				}
				if (StopLatched) {
					ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), $"已被急停（{StopLatchSource}）：不會自動開跑或匹配，解除後從下一場開始。");
					ImGui.SameLine();
					if (ImGui.SmallButton("解除急停")) ClearStopLatch("按下「解除急停」");
				}
				ImGui.Separator();
				DrawRaceInfo();
				if (!Configuration.Enabled) return;
				if (SessionActive) {
					if (ImGui.Button("停止")) StopSession("按下「停止」");
					ImGui.SameLine();
					ImGui.TextColored(green, "本次執行中");
				} else {
					if (ImGui.Button("開始")) StartFromUi();
					ImGui.SameLine();
					ImGui.TextDisabled("未開始：載入插件、進賽道、登入都不會自動開始");
				}
				if (ImGui.Checkbox("進入指定地點自動循環匹配", ref Configuration.AutoDuty)) {
					Configuration.Save();
					if (Configuration.AutoDuty) {
						ClearStopLatch("勾選自動循環匹配");
						if (SessionActive && InAutoDutyTerritory()) RequestRace();
					}
				}
				ImGui.SameLine();
				if (ImGui.Button("立刻匹配")) {
					StartSession("按下「立刻匹配」");
					RequestRace();
				}
				if (ImGui.InputText("循環區域(用豎線|分隔)", ref Configuration.AutoDutyTerritory, 256)) Configuration.Save();
				if (ImGui.InputInt("循環報名前延遲(s)", ref Configuration.AutoDutyWait)) { Configuration.Normalize(); Configuration.Save(); }
				if (ImGui.InputInt("進賽道後開跑延遲(s)", ref Configuration.RaceStartWait)) { Configuration.Normalize(); Configuration.Save(); }
				if (RaceChocoboManagerAvailable) {
					var mgr = RaceChocoboManager.Instance();
					ImGui.Text($"當前區域: {ClientState.TerritoryType}, 競賽等級: {mgr->Rank}, 經驗: {mgr->ExperienceCurrent}/{mgr->ExperienceMax}, 上場獲得: {LastRaceExpGain}");
					ImGui.Text($"可訓練次數: {mgr->SessionsAvailable}");
					ImGui.TextUnformatted($"最高速度:{mgr->MaximumSpeed}% 加速力:{mgr->Acceleration}% 體力:{mgr->Endurance}% 持久力:{mgr->Stamina}% 適應力:{mgr->Cunning}%");
					DrawAbility("先天性", mgr->AbilityHereditary);
					ImGui.SameLine();
					DrawAbility("後天性", mgr->AbilityLearned);
				} else {
					ImGui.Text($"當前區域: {ClientState.TerritoryType}");
					ImGui.TextColored(new Vector4(1f, 0.6f, 0f, 1f), "讀不到陸行鳥競賽資訊（遊戲改版後位址對不上）：等級、經驗、屬性無法顯示，40 級自動停止也不會作用。");
				}
				if (ImGui.InputInt("按鍵時長(ms)", ref Configuration.PressMs)) { Configuration.Normalize(); Configuration.Save(); }
				if (ImGui.Checkbox("配速看體力與進度", ref Configuration.SmartPacing)) Configuration.Save();
				TcUi.InfoMarker("先保證放開加速（巡航）撐得到終點，多出來的體力才按住加速；體力夠全程加速就全開，跑到 80% 起全開；體力消耗無效或超級衝刺中一律按住。每 1% 路程耗多少體力每場實測（量不夠時用上一場的值），賽後在 log 記一行體力曲線。體力或進度還沒讀到時照舊做法。開著時下面三項「超速」設定不使用；關掉＝舊做法（看超速圖示放開加速）。");
				var smartPacing = Configuration.SmartPacing;
				if (smartPacing) ImGui.BeginDisabled();
				if (ImGui.InputFloat("超速也加速機率", ref Configuration.SpeedHighW, 1)) Configuration.Save();
				if (smartPacing) TcUi.HoverTip("「配速看體力與進度」開著時不使用這一項；關掉配速才照這裡的設定加速。");
				if (ImGui.Checkbox("低體力/路長禁用超速加速", ref Configuration.DisableSpeedUpWhenLowHP)) Configuration.Save();
				if (smartPacing) TcUi.HoverTip("「配速看體力與進度」開著時不使用這一項；關掉配速才照這裡的設定加速。");
				if (ImGui.Checkbox("高體力/路長強制超速加速(後25%)", ref Configuration.EnableSpeedUpWhenHighHP)) Configuration.Save();
				if (smartPacing) TcUi.HoverTip("「配速看體力與進度」開著時不使用這一項；關掉配速才照這裡的設定加速。");
				if (smartPacing) ImGui.EndDisabled();
				if (ImGui.Checkbox("自動使用道具", ref Configuration.AutoUseItem)) Configuration.Save();
				if (ImGui.Checkbox("道具／技能看時機使用", ref Configuration.SmartItemSkill)) Configuration.Save();
				TcUi.InfoMarker("依道具與能力的種類和當下局面才使用：回體力的等體力低（且不溢補）、攻擊前方的等前方有對手、解除弱化的等身上有弱化、超級衝刺留到終盤；前方路線上快撿到道具箱、持有超過 30 秒時直接用掉（治療劑、體力之藥、體力互換除外，留著等時機），接近終點時全部用掉。認不出種類時照舊做法。關掉＝舊做法（道具拿到就用、技能 2 每 20 秒）。技能 3 只在這個模式下使用（按鍵在「按鍵」頁）。");
				if (ImGui.Checkbox("道具／技能直接觸發熱鍵列", ref Configuration.DirectHotbar)) Configuration.Save();
				TcUi.InfoMarker("比賽中的道具與技能直接觸發熱鍵列上那一格（和用滑鼠點一樣，由遊戲自己驗證），不送按鍵，遊戲視窗不在前景也能用；格子的內容也改從熱鍵列讀，不靠圖示。找不到遊戲函式或熱鍵列上沒有賽鳥格子時，改用送鍵並在聊天欄提示一次。關掉＝一律送鍵（需要遊戲在前景）。");
				if (ImGui.Checkbox("加速／轉向直接送指令", ref Configuration.DirectMovement)) {
					Configuration.Save();
					EnsureDirectDrive();
				}
				TcUi.InfoMarker("加速、轉向與跳躍改成直接回答遊戲自己的賽鳥輸入處理「有沒有按下」，由遊戲照按鍵時的流程送出指令（衝刺、轉向動畫照常），不送按鍵，遊戲視窗不在前景也能用；你自己按著方向鍵時以你的操作為準。找不到遊戲函式時改用送鍵並在聊天欄提示一次。關掉＝送鍵（需要遊戲在前景）。");
				if (ImGui.Checkbox("沿內建賽道路線跑", ref Configuration.TrackRoutes)) Configuration.Save();
				TcUi.InfoMarker("沒有即時要閃的障礙或要撿的道具時，沿三條賽道內建的車道路線轉向：彎道挑到前方 40 米最短的車道（內側），直路維持目前車道；起跑區不轉向。路線取自 Saucy（原作者註明來自 Chocoholic）。下一場開始生效。關掉＝舊做法（用插件自己記錄的賽道記憶）。");
				if (ImGui.Checkbox("滿級模式", ref Configuration.MaxLevelMode)) Configuration.Save();
				ImGui.Separator();
				ImGui.Text($"可使用物品：{(canUseItem ? "是" : "否")}。超速：{(speedHigh ? "是" : "否")}。L:{L}。H:{H}");
				ImGui.TextDisabled($"道具材質：{CanUseItemDebug}");
				if (Configuration.SmartItemSkill)
					ImGui.TextDisabled($"看時機：道具 {(SlotItem < 0 ? "?" : SlotItem.ToString())}　技能 2 {(SlotAbility2 > 0 ? SlotAbility2.ToString() : "?")}　技能 3 {(SlotAbility3 > 0 ? SlotAbility3.ToString() : "?")}");
				if (Configuration.DirectHotbar) {
					if (RaceHotbar.LastStatus == RaceHotbar.ReadStatus.Ok)
						ImGui.TextDisabled($"熱鍵列：道具格 {RaceHotbar.ItemSlot}（{RaceHotbar.Item}）、技能格 {RaceHotbar.Ability2Slot}（{RaceHotbar.Ability2}）／{RaceHotbar.Ability3Slot}（{RaceHotbar.Ability3}）");
					else
						ImGui.TextDisabled($"熱鍵列：{RaceHotbar.LastStatus switch {
							RaceHotbar.ReadStatus.NoRaceSlots => "沒有賽鳥格子（比賽中才會有）",
							RaceHotbar.ReadStatus.NoFunction => "觸發函式找不到，改用送鍵",
							_ => "?（比賽中才讀）",
						}}");
				}
				if (Configuration.DirectMovement)
					ImGui.TextDisabled($"加速／轉向直送：{RaceDirectDrive.State switch {
						RaceDirectDrive.InitState.Ready => "已就緒",
						RaceDirectDrive.InitState.NotTried => "?（還沒掛上）",
						_ => $"不可用，改用送鍵（{RaceDirectDrive.StateDetail}）",
					}}");
				var (tPct, remU, totU) = TrackMemory.GetTrackProgress(ClientState.TerritoryType, ObjectTable.LocalPlayer!.Position);
				// 分段寫進堆疊緩衝再交給 ImGui，免得每幀組出好幾個暫存字串。
				Span<char> line = stackalloc char[320];
				var n = 0;
				int w;
				if (HpPercent < 0) line.TryWrite($"體力：?", out w); else line.TryWrite($"體力：{HpPercent:F0}", out w);
				n += w;
				line[n..].TryWrite($" / ", out w); n += w;
				if (RaceProgressPct < 0) line[n..].TryWrite($"進度：?", out w); else line[n..].TryWrite($"進度：{RaceProgressPct:F0}%（剩餘 {RaceRemainingPct}%）", out w);
				n += w;
				if (totU > 0) { line[n..].TryWrite($" / 賽道記憶估計：{tPct:F1}% 剩餘 {remU:F0}/{totU:F0}u", out w); n += w; }
				line[n..].TryWrite($" / 速度：{CurrentSpeed:F1} u/s", out w); n += w;
				ImGui.Text(line[..n]);
			var jumpLead = RaceAvoid.JumpLead(CurrentSpeed, Configuration.JumpPeakTime, 0f);
			ImGui.TextDisabled($"跳躍：峰值時間 {Configuration.JumpPeakTime:F2}s  峰值高度 {Configuration.JumpPeakHeight:F2}u  預判距離 {jumpLead:F1}u");
				var events = GetEventObjects(_eventBuf);
				if (events.Count > 0 && BeginObjTable(EventHeader)) {
					var self = ObjectTable.LocalPlayer!;
					var selfPos = self.Position;
					foreach (var obj in events) {
						var name = "UNK";
						if (BadObjectType.TryGetValue(obj.BaseId, out var v1)) name = v1;
						if (GoodObjectType.TryGetValue(obj.BaseId, out var v2)) name = v2;
						var side = GetTargetSide(self, obj);
						var pos = obj.Position;
						ImGui.TableNextRow();
						ImGui.TableSetColumnIndex(0); ImGui.Text(DirectionName(side));
						ImGui.TableSetColumnIndex(1); ImGui.Text($"{pos.X}");
						ImGui.TableSetColumnIndex(2); ImGui.Text($"{pos.Y}");
						ImGui.TableSetColumnIndex(3); ImGui.Text($"{pos.Z}");
						ImGui.TableSetColumnIndex(4); ImGui.Text($"{(int)Vector3.Distance(selfPos, pos)}");
						ImGui.TableSetColumnIndex(5); ImGui.Text($"{obj.BaseId}");
						ImGui.TableSetColumnIndex(6); ImGui.Text(name);
					}
					ImGui.EndTable();
				}
			});
			NewTab("背包", () => {
				if (ImGui.InputInt("篩選星級(OR)", ref Configuration.CcbMaxStar)) Configuration.Save();
				List<string[]> data = [];
				string? name = null;
				string? itemType = null;
				string? color = null;
				string? pedigree = null;
				string? ability = null;
				string? breedCount = null;
				try {
					var itemDetailPtr = GameGui.GetAddonByName("ItemDetail", 1).Address;
					var ItemDetail = (AtkUnitBase*)itemDetailPtr;
					// addon 不存在時不解參考（這是 UI 繪製路徑，每幀都會走到）。
					if (itemDetailPtr != nint.Zero && ItemDetail->IsVisible) {
						foreach (var TextNode in AllAtkUnitBaseByType(ItemDetail, (int)NodeType.Text)) {
							// GetAsAtkTextNode() 是 [MemberFunction] 原生呼叫，回 null 時 ->NodeText 就是存取違規；
							// TextOfNode 逐層驗過，取不到回空字串（Contains 對空字串本來就 false）。
							var str = TextOfNode(TextNode.Node);
							if (str.Contains("性陸行鳥配種登記書")) { name = str; itemType = "配種"; }
							else if (str.Contains("性陸行鳥出賽登記書")) { name = str; itemType = "出賽"; }
							else if (str.Contains("性陸行鳥退役登記書")) { name = str; itemType = "退役"; }
						}
						foreach (var BaseComponentNodeA in AllAtkUnitBaseByType(ItemDetail, 1005)) {
							// GetComponent() 回 null 時 ->UldManager 是存取違規入口。
							var component = ComponentOf(BaseComponentNodeA.Node);
							if (component == null) continue;
							var TextNodeA = AllAtkUnitBaseByType(component->UldManager, (int)NodeType.Text);
							foreach (var TextNode in TextNodeA) {
								var str = TextOfNode(TextNode.Node);
								if (str.Contains("顏色：")) color = str;
								else if (str.Contains("血統等級：")) pedigree = str;
								else if (str.Contains("競賽能力：")) ability = str;
								else if (str.Contains("可交配次數：")) breedCount = str;
							}
						}
						foreach (var node in AllAtkUnitBaseByType(ItemDetail, (int)NodeType.Res)) {
							var BaseComponentNodeA = AllAtkUnitBaseByType(node.Node, 1004);
							if (BaseComponentNodeA.Count != 5) continue;
							foreach (var BaseComponentNode in BaseComponentNodeA) {
								var starComponent = ComponentOf(BaseComponentNode.Node);
								if (starComponent == null) continue;
								var ResNode = FirstAtkUnitBaseByType(starComponent->UldManager, (int)NodeType.Res);
								var ndata = AllAtkUnitBaseByType(ResNode, (int)NodeType.Text);
								ndata.Reverse();
								var d = new string[3];
								foreach (var str in ndata.Select(TextNode => TextOfNode(TextNode.Node))) {
									if (str.StartsWith("\u0002H\u0004")) {
										var sp = str.Split('\u3000');
										d[1] = sp[0].Substring(32, 4);
										d[2] = sp[1].Substring(32, 4);
									} else d[0] = str;
								}
								data.Add(d);
							}
						}
					}
				} catch (Exception) {
					// ignored
				}
				var isValid = data.Count != 0 && name != null && itemType != null && color != null;
				var maxcount = 0;
				foreach (var obj in data) {
					foreach (var p in obj) {
						if (p.IsNullOrEmpty()) { isValid = false; break; }
					}
					if (!isValid) break;
					if (obj[1] == "\u2605\u2605\u2605\u2605" && obj[2] == "\u2605\u2605\u2605\u2605") maxcount++;
				}
				if (isValid) {
					var preserve = Configuration.CcbMaxStar <= maxcount;
					var maleColor = new Vector4(0.4f, 0.6f, 1f, 1f);
					var femaleColor = new Vector4(1f, 0.5f, 0.6f, 1f);
					var yellowBg = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 0.5f, 0.15f));
					var lineH = ImGui.GetTextLineHeightWithSpacing();
					foreach (var row in data) {
						var fullStar = row[1] == "★★★★" && row[2] == "★★★★";
						var rowPos = ImGui.GetCursorScreenPos();
						if (fullStar)
							ImGui.GetWindowDrawList().AddRectFilled(rowPos, new Vector2(rowPos.X + ImGui.GetContentRegionAvail().X, rowPos.Y + lineH), yellowBg);
						ImGui.Text(row[0]);
						ImGui.SameLine(75);
						ImGui.TextColored(maleColor, $"♂{row[1]}");
						ImGui.SameLine(165);
						ImGui.TextColored(femaleColor, $"♀{row[2]}");
					}
					ImGui.Separator();
					var isMale = name!.Contains("雄");
					var genderColor = isMale ? maleColor : femaleColor;
					var genderSym = isMale ? "♂" : "♀";
					var pedigreeVal = pedigree != null ? pedigree[(pedigree.IndexOf('：') + 1)..] : "?";
					var colorVal = color != null ? color[(color.IndexOf('：') + 1)..] : "?";
					var breedVal = breedCount != null ? breedCount[(breedCount.IndexOf('：') + 1)..] : null;
					var abilityVal = ability != null ? ability[(ability.IndexOf('：') + 1)..] : "?";
					ImGui.TextColored(genderColor, genderSym);
					ImGui.SameLine();
					if (itemType == "出賽") {
						var tPos = ImGui.GetCursorScreenPos();
						var tSize = ImGui.CalcTextSize($"[{itemType}]");
						ImGui.GetWindowDrawList().AddRectFilled(tPos, new Vector2(tPos.X + tSize.X, tPos.Y + tSize.Y), ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 0.3f, 0.4f)));
					}
					ImGui.Text($"[{itemType}]");
					ImGui.SameLine(); ImGui.Text($"  血統:{pedigreeVal}  {colorVal}");
					ImGui.Text($"競賽能力:{abilityVal}");
					var line3 = $"滿星:{maxcount}";
					if (breedVal != null) line3 += $"  可交配:{breedVal}";
					ImGui.Text(line3);
					ImGui.PushStyleColor(ImGuiCol.Text, preserve ? green : red);
					ImGui.Text($"建議{(preserve ? "保留" : "捨棄")}");
					ImGui.PopStyleColor();
				} else ImGui.Text("滑鼠移動到配種登記書上以查看");
			});
			NewTab("按鍵", () => {
				var KC_W = Configuration.KC_W;
				if (ImGui.InputInt("KC_W(前)", ref KC_W)) {
					Configuration.KC_W = KC_W;
					Configuration.Save();
				}
				var KC_A = Configuration.KC_A;
				if (ImGui.InputInt("KC_A(左)", ref KC_A)) {
					Configuration.KC_A = KC_A;
					Configuration.Save();
				}
				var KC_D = Configuration.KC_D;
				if (ImGui.InputInt("KC_D(右)", ref KC_D)) {
					Configuration.KC_D = KC_D;
					Configuration.Save();
				}
				var KC_SPACE = Configuration.KC_SPACE;
				if (ImGui.InputInt("KC_SPACE(跳)", ref KC_SPACE)) {
					Configuration.KC_SPACE = KC_SPACE;
					Configuration.Save();
				}
				var KC_1 = Configuration.KC_1;
				if (ImGui.InputInt("KC_1(技能1)", ref KC_1)) {
					Configuration.KC_1 = KC_1;
					Configuration.Save();
				}
				var KC_2 = Configuration.KC_2;
				if (ImGui.InputInt("KC_2(技能2)", ref KC_2)) {
					Configuration.KC_2 = KC_2;
					Configuration.Save();
				}
				var KC_3 = Configuration.KC_3;
				if (ImGui.InputInt("KC_3(技能3)", ref KC_3)) {
					Configuration.KC_3 = KC_3;
					Configuration.Save();
				}
			});
			NewTab("賽道", () => {
				if (TcUi.InfoMarker(sameLine: false)) {
					using var tip = TcUi.BeginTooltip();
					ImGui.TextUnformatted($"記錄好/壞物件位置與路點，{TrackMemory.ConfirmCount}場後視為確認，用於精準閃避時機與彎道預轉向");
				}
				ImGui.SameLine();
				ImGui.TextDisabled(TrackMemory.SavePath);
				ImGui.SameLine();
				if (ImGui.SmallButton("開啟資料夾"))
					System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{TrackMemory.SavePath}\"");
				ImGui.SameLine();
				if (ImGui.SmallButton("複製路徑"))
					ImGui.SetClipboardText(TrackMemory.SavePath);
				ImGui.Separator();
				// 邊界模式控制
				if (!Configuration.BoundaryMode) {
					if (ImGui.Button("開始邊界校正（自動跑2場）")) {
						Configuration.BoundaryMode = true;
						Configuration.BoundaryPhase = 1;
						Configuration.Save();
					}
				} else {
					var phaseStr = Configuration.BoundaryPhase == 1 ? "第1場：靠左側行駛中..." : "第2場：靠右側行駛中...";
					ImGui.TextColored(new Vector4(1f, 0.8f, 0.1f, 1f), $"[邊界模式] {phaseStr}");
					ImGui.SameLine();
					if (ImGui.SmallButton("取消")) {
						Configuration.BoundaryMode = false;
						Configuration.BoundaryPhase = 0;
						Configuration.Save();
					}
				}
				ImGui.Separator();
				// 進入賽道時自動切換，否則預設 390
				var cur = ClientState.TerritoryType;
				if (cur is 389 or 390 or 391) _mapTerritory = cur;
				else if (_mapTerritory == 0) _mapTerritory = 390;
				// 路線圖（在物件資料上方）
				var territories = Territories;
				foreach (var t in territories) {
					if (t != territories[0]) ImGui.SameLine();
					if (ImGui.RadioButton($"{t}", _mapTerritory == t)) _mapTerritory = t;
				}
				DrawRouteMap(_mapTerritory);
				DrawElevationProfile(_mapTerritory);
				// 圖例
				var dl2 = ImGui.GetWindowDrawList();
				var dot = ImGui.ColorConvertFloat4ToU32;
				{
					var lp = ImGui.GetCursorScreenPos();
					dl2.AddLine(lp + new Vector2(2, 8), lp + new Vector2(12, 8), dot(new Vector4(0.3f, 0.6f, 1f, 0.7f)), 2);
					ImGui.SetCursorScreenPos(lp + new Vector2(16, 0)); ImGui.TextDisabled("路線");
					ImGui.SameLine();
					lp = ImGui.GetCursorScreenPos();
					dl2.AddCircleFilled(lp + new Vector2(6, 8), 3, dot(new Vector4(0.2f, 0.8f, 0.2f, 1)));
					ImGui.SetCursorScreenPos(lp + new Vector2(14, 0)); ImGui.TextDisabled("確認路點");
					ImGui.SameLine();
					lp = ImGui.GetCursorScreenPos();
					dl2.AddCircleFilled(lp + new Vector2(6, 8), 2, dot(new Vector4(0.35f, 0.35f, 0.35f, 1)));
					ImGui.SetCursorScreenPos(lp + new Vector2(14, 0)); ImGui.TextDisabled("未確認");
					ImGui.SameLine();
					lp = ImGui.GetCursorScreenPos();
					dl2.AddCircleFilled(lp + new Vector2(6, 8), 4, dot(new Vector4(1f, 0.25f, 0.25f, 1)));
					ImGui.SetCursorScreenPos(lp + new Vector2(14, 0)); ImGui.TextDisabled("危險");
					ImGui.SameLine();
					lp = ImGui.GetCursorScreenPos();
					dl2.AddCircleFilled(lp + new Vector2(6, 8), 4, dot(new Vector4(1f, 0.9f, 0.1f, 1)));
					ImGui.SetCursorScreenPos(lp + new Vector2(14, 0)); ImGui.TextDisabled("好物件");
					ImGui.SameLine();
					lp = ImGui.GetCursorScreenPos();
					dl2.AddCircleFilled(lp + new Vector2(6, 8), 4, dot(new Vector4(1f, 1f, 1f, 1)));
					ImGui.SetCursorScreenPos(lp + new Vector2(14, 0)); ImGui.TextDisabled("玩家");
					ImGui.SameLine();
					lp = ImGui.GetCursorScreenPos();
					dl2.AddLine(lp + new Vector2(2, 8), lp + new Vector2(12, 8), dot(new Vector4(0.2f, 0.9f, 0.9f, 0.8f)), 2);
					ImGui.SetCursorScreenPos(lp + new Vector2(16, 0)); ImGui.TextDisabled("左邊界");
					ImGui.SameLine();
					lp = ImGui.GetCursorScreenPos();
					dl2.AddLine(lp + new Vector2(2, 8), lp + new Vector2(12, 8), dot(new Vector4(1f, 0.5f, 0.1f, 0.8f)), 2);
					ImGui.SetCursorScreenPos(lp + new Vector2(16, 0)); ImGui.TextDisabled("右邊界");
					ImGui.SameLine();
					lp = ImGui.GetCursorScreenPos();
					dl2.AddCircleFilled(lp + new Vector2(6, 8), 4, dot(new Vector4(0.75f, 0.3f, 1f, 1f)));
					ImGui.SetCursorScreenPos(lp + new Vector2(14, 0)); ImGui.TextDisabled("敵人");
					ImGui.NewLine();
				}
				ImGui.Separator();
				// 各賽道物件資料
				foreach (var t in territories) {
					var data = TrackMemory.GetData(t);
					if (data == null) { ImGui.TextDisabled($"地圖 {t}：無資料"); continue; }
					var confirmedObjs = 0;
					foreach (var o in data.Objects)
						if (o.SeenCount >= TrackMemory.ConfirmCount) confirmedObjs++;
					var confirmedWps = 0;
					foreach (var w in data.Waypoints)
						if (w.SeenCount >= TrackMemory.ConfirmCount) confirmedWps++;
					var path = TrackMemory.GetOrderedPath(t);
					var pathLen = 0f;
					for (var i = 0; i < path.Count - 1; i++)
						pathLen += Vector2.Distance(new Vector2(path[i].X, path[i].Z), new Vector2(path[i+1].X, path[i+1].Z));
					ImGui.Text($"地圖 {t}：物件 {data.Objects.Count}({confirmedObjs}確認)  路點 {data.Waypoints.Count}({confirmedWps}確認)  路徑 {path.Count}點/{pathLen:F0}u");
					ImGui.SameLine();
					if (ImGui.SmallButton($"清除##{t}")) TrackMemory.Clear(t);
					if (data.Objects.Count > 0 && BeginObjTable(TrackObjHeader)) {
						foreach (var o in data.Objects) {
							var name = "";
							if (BadObjectType.TryGetValue(o.DataId, out var b)) name = b;
							else if (GoodObjectType.TryGetValue(o.DataId, out var g)) name = g;
							ImGui.TableNextRow();
							ImGui.TableSetColumnIndex(0); ImGui.Text($"{o.DataId}");
							ImGui.TableSetColumnIndex(1); ImGui.Text(name);
							ImGui.TableSetColumnIndex(2); ImGui.Text($"{o.SeenCount}");
							ImGui.TableSetColumnIndex(3); ImGui.Text(o.SeenCount >= TrackMemory.ConfirmCount ? "✓" : "");
						}
						ImGui.EndTable();
					}
				}
			});
			NewTab("物件", () => {
				TcUi.InfoMarker("顯示附近所有物件，用於識別障礙怪物 DataId", sameLine: false);
				var nearby = GetNearbyObjects(_nearBuf);
				if (nearby.Count > 0 && BeginObjTable(NearHeader)) {
					var selfPos = ObjectTable.LocalPlayer!.Position;
					foreach (var obj in nearby) {
						var pos = obj.Position;
						var tag = "";
						if (GoodObjectType.TryGetValue(obj.BaseId, out var g)) tag = g;
						else if (BadObjectType.TryGetValue(obj.BaseId, out var b)) tag = b;
						ImGui.TableNextRow();
						ImGui.TableSetColumnIndex(0); ImGui.Text(KindName(obj.ObjectKind));
						ImGui.TableSetColumnIndex(1); ImGui.Text($"{obj.BaseId}");
						ImGui.TableSetColumnIndex(2); ImGui.Text($"{(int)Vector3.Distance(selfPos, pos)}");
						ImGui.TableSetColumnIndex(3); ImGui.Text($"{pos.X:F1}");
						ImGui.TableSetColumnIndex(4); ImGui.Text($"{pos.Y:F1}");
						ImGui.TableSetColumnIndex(5); ImGui.Text($"{pos.Z:F1}");
						ImGui.TableSetColumnIndex(6); ImGui.Text(tag);
						ImGui.TableSetColumnIndex(7); ImGui.Text(NameOf(obj));
					}
					ImGui.EndTable();
				}
			});
			ImGui.EndTabBar();
		}
	}
}