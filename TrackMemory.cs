using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dalamud.Utility;

namespace LatihasChocobo;

public class TrackedObject {
	public uint DataId { get; set; }
	public float X { get; set; }
	public float Y { get; set; }
	public float Z { get; set; }
	public int SeenCount { get; set; }
	[JsonIgnore] public Vector3 Position => new(X, Y, Z);
}

public class TrackWaypoint {
	public float X { get; set; }
	public float Y { get; set; }
	public float Z { get; set; }
	public float Rotation { get; set; }
	public int SeenCount { get; set; }
	[JsonIgnore] public Vector3 Position => new(X, Y, Z);
}

public class TrackData {
	public List<TrackedObject> Objects { get; set; } = [];
	public List<TrackWaypoint> Waypoints { get; set; } = [];
	public List<TrackWaypoint> LeftBoundary { get; set; } = [];
	public List<TrackWaypoint> RightBoundary { get; set; } = [];
}

public static class TrackMemory {
	private const float ObjMerge = 7f;
	private const float WpMerge = 10f;
	private const float WpStep = 5f;
	public const int ConfirmCount = 2;

	// Init 在插件建構子最前面設好，早於任何會讀寫的路徑。
	private static string _savePath = null!;
	private static Dictionary<ushort, TrackData> _db = new();
	private static readonly Dictionary<ushort, List<TrackWaypoint>> _pathCache = new();

	private static readonly List<TrackedObject> _curObjs = [];
	private static readonly List<TrackWaypoint> _curWps = [];
	private static Vector3 _lastWpPos;

	private static readonly List<TrackWaypoint> _curBoundary = [];
	private static Vector3 _lastBoundaryPos;

	public static void Init(string dir) {
		_savePath = Path.Combine(dir, "track_memory.json");
		Load();
	}

	// 讀壞時選「先備份再用空資料」：下一場比賽結束或清除賽道時會整份覆寫原檔。
	private static void Load() {
		if (!File.Exists(_savePath)) return;
		string? problem;
		try {
			var loaded = JsonSerializer.Deserialize<Dictionary<ushort, TrackData>>(File.ReadAllText(_savePath));
			if (loaded != null) {
				var fixes = SanitizeLoaded(loaded);
				_db = loaded;
				if (fixes > 0) Plugin.Log.Information($"[賽道記憶] track_memory.json 有 {fixes} 處是 null（手改或外來的檔），已補成空資料或略過該區域。");
				return;
			}
			problem = "內容無法辨識（解析結果是 null）";
		} catch (Exception e) {
			problem = $"{e.GetType().Name}: {e.Message}";
		}
		_db = new();
		ConfigFileSafety.BackupUnreadable(_savePath, $"賽道記憶讀不懂（{problem}），這次改用空資料",
			"下一場比賽結束或清除賽道時，會用目前的資料整份覆寫 track_memory.json。",
			m => Plugin.Log.Information("{Message:l}", m));
	}

	// 讀進來的值可能有 null（整區、某個清單或清單裡的元素）；不補的話之後每幀都在 LINQ 上擲例外。
	internal static int SanitizeLoaded(Dictionary<ushort, TrackData> db) {
		var fixes = 0;
		foreach (var key in db.Keys.ToList()) {
			var d = db[key];
			if (d is null) { db.Remove(key); fixes++; continue; }
			if (d.Objects is null) { d.Objects = []; fixes++; }
			if (d.Waypoints is null) { d.Waypoints = []; fixes++; }
			if (d.LeftBoundary is null) { d.LeftBoundary = []; fixes++; }
			if (d.RightBoundary is null) { d.RightBoundary = []; fixes++; }
			fixes += d.Objects.RemoveAll(o => o is null);
			fixes += d.Waypoints.RemoveAll(w => w is null);
			fixes += d.LeftBoundary.RemoveAll(w => w is null);
			fixes += d.RightBoundary.RemoveAll(w => w is null);
		}
		return fixes;
	}

	public static void Save() {
		try {
			ConfigFileSafety.RequireBackup(_savePath);
			FilesystemUtil.WriteAllTextSafe(_savePath, JsonSerializer.Serialize(_db, new JsonSerializerOptions { WriteIndented = true }));
		}
		catch (Exception e) { Plugin.Log.Warning("[設定] 寫入 track_memory.json 失敗（{Type}: {Error}），原檔維持上一次的內容。", e.GetType().Name, e.Message); }
	}

	public static void StartRace() {
		_curObjs.Clear();
		_curWps.Clear();
		_lastWpPos = Vector3.Zero;
	}

	public static void StartBoundaryRace() {
		_curBoundary.Clear();
		_lastBoundaryPos = Vector3.Zero;
	}

	public static void RecordBoundaryWaypoint(Vector3 pos, float rot) {
		if (Vector3.Distance(pos, _lastBoundaryPos) < WpStep) return;
		_lastBoundaryPos = pos;
		_curBoundary.Add(new TrackWaypoint { X = pos.X, Y = pos.Y, Z = pos.Z, Rotation = rot });
	}

	public static void EndBoundaryRace(ushort territory, bool isLeft) {
		if (!_db.ContainsKey(territory)) _db[territory] = new TrackData();
		var data = _db[territory];
		var target = isLeft ? data.LeftBoundary : data.RightBoundary;
		foreach (var w in _curBoundary) {
			var match = target.FirstOrDefault(e => Vector3.Distance(e.Position, w.Position) < WpMerge);
			if (match != null) {
				var sx = MathF.Sin(match.Rotation) * match.SeenCount + MathF.Sin(w.Rotation);
				var cx = MathF.Cos(match.Rotation) * match.SeenCount + MathF.Cos(w.Rotation);
				match.Rotation = MathF.Atan2(sx, cx);
				match.SeenCount++;
			} else {
				target.Add(new TrackWaypoint { X = w.X, Y = w.Y, Z = w.Z, Rotation = w.Rotation, SeenCount = 1 });
			}
		}
		Save();
		_curBoundary.Clear();
	}

	public static List<TrackWaypoint> GetBoundaryPath(ushort territory, bool isLeft) {
		if (!_db.TryGetValue(territory, out var data)) return [];
		return isLeft ? data.LeftBoundary : data.RightBoundary;
	}

	// 移動障礙怪物(3596)位置不固定，不記入賽道記憶
	private static readonly HashSet<uint> SkipRecording = [3596];

	public static void RecordObject(uint dataId, Vector3 pos) {
		if (SkipRecording.Contains(dataId)) return;
		// 每幀每個物件呼叫：用迴圈不用捕獲參數的 lambda（閉包在方法入口就配置）。
		foreach (var o in _curObjs)
			if (o.DataId == dataId && Vector3.Distance(o.Position, pos) < ObjMerge) return;
		_curObjs.Add(new TrackedObject { DataId = dataId, X = pos.X, Y = pos.Y, Z = pos.Z });
	}

	public static void RecordWaypoint(Vector3 pos, float rot) {
		if (Vector3.Distance(pos, _lastWpPos) < WpStep) return;
		_lastWpPos = pos;
		_curWps.Add(new TrackWaypoint { X = pos.X, Y = pos.Y, Z = pos.Z, Rotation = rot });
	}

	// 記錄對手位置作為賽道路點（對手一定在賽道上）
	public static void RecordOpponentWaypoint(Vector3 pos, float rot) {
		foreach (var w in _curWps)
			if (Vector3.Distance(w.Position, pos) < WpStep) return;
		_curWps.Add(new TrackWaypoint { X = pos.X, Y = pos.Y, Z = pos.Z, Rotation = rot });
	}

	public static void EndRace(ushort territory) {
		if (!_db.ContainsKey(territory)) _db[territory] = new TrackData();
		var data = _db[territory];

		foreach (var o in _curObjs) {
			var match = data.Objects.FirstOrDefault(e => e.DataId == o.DataId && Vector3.Distance(e.Position, o.Position) < ObjMerge);
			if (match != null) match.SeenCount++;
			else data.Objects.Add(new TrackedObject { DataId = o.DataId, X = o.X, Y = o.Y, Z = o.Z, SeenCount = 1 });
		}

		foreach (var w in _curWps) {
			var match = data.Waypoints.FirstOrDefault(e => Vector3.Distance(e.Position, w.Position) < WpMerge);
			if (match != null) {
				// circular average for rotation
				var sx = MathF.Sin(match.Rotation) * match.SeenCount + MathF.Sin(w.Rotation);
				var cx = MathF.Cos(match.Rotation) * match.SeenCount + MathF.Cos(w.Rotation);
				match.Rotation = MathF.Atan2(sx, cx);
				match.SeenCount++;
			} else {
				data.Waypoints.Add(new TrackWaypoint { X = w.X, Y = w.Y, Z = w.Z, Rotation = w.Rotation, SeenCount = 1 });
			}
		}

		_pathCache.Remove(territory);
		Save();
		_curObjs.Clear();
		_curWps.Clear();
	}

	// 從已確認路點建立有序路徑（nearest-neighbor，從最南端出發）
	private static List<TrackWaypoint> BuildOrderedPath(List<TrackWaypoint> wps) {
		if (wps.Count < 2) return wps;
		var remaining = new List<TrackWaypoint>(wps);
		var path = new List<TrackWaypoint>();
		var cur = remaining.MinBy(w => w.Z)!;
		path.Add(cur); remaining.Remove(cur);
		const float maxStep = 25f;
		while (remaining.Count > 0) {
			var fwd = new Vector2(MathF.Sin(cur.Rotation), MathF.Cos(cur.Rotation));
			var next = remaining
				.Select(w => {
					var toW = new Vector2(w.X - cur.X, w.Z - cur.Z);
					var dist2D = toW.Length();
					var dot = dist2D > 0 ? Vector2.Dot(fwd, toW / dist2D) : 0f;
					// 以 3D 距離過濾，但用 2D 方向評分
					var dist3D = Vector3.Distance(cur.Position, w.Position);
					return (w, dist2D, dist3D, dot);
				})
				.Where(x => x.dist3D < maxStep && x.dot > 0.1f)
				.OrderBy(x => x.dist3D / (x.dot + 0.5f))
				.Select(x => x.w)
				.FirstOrDefault();
			if (next == null) break;
			path.Add(next); remaining.Remove(next);
			cur = next;
		}
		return path;
	}

	// 沒有資料時回傳的共用空清單：呼叫端都只讀（每幀路徑不再每次 new）。
	private static readonly List<TrackWaypoint> NoPath = [];

	public static List<TrackWaypoint> GetOrderedPath(ushort territory) {
		if (_pathCache.TryGetValue(territory, out var cached)) return cached;
		if (!_db.TryGetValue(territory, out var data)) return NoPath;
		var confirmed = data.Waypoints.Where(w => w.SeenCount >= ConfirmCount).ToList();
		var path = BuildOrderedPath(confirmed);
		_pathCache[territory] = path;
		return path;
	}

	public static bool IsConfirmed(ushort territory, uint dataId, Vector3 pos) {
		if (!_db.TryGetValue(territory, out var d)) return false;
		foreach (var o in d.Objects)
			if (o.DataId == dataId && o.SeenCount >= ConfirmCount && Vector3.Distance(o.Position, pos) < ObjMerge) return true;
		return false;
	}

	// 邊界修正：若玩家太靠近左/右邊界，回傳應向哪側修正
	// 只取 localRadius 範圍內的邊界點，避免彎道時抓到遠處不相關段落
	public static Plugin.Direction GetBoundaryCorrection(ushort territory, Vector3 playerPos, float warningDist = 4f, float localRadius = 15f) {
		if (!_db.TryGetValue(territory, out var data)) return Plugin.Direction.InValid;
		if (data.LeftBoundary.Count == 0 || data.RightBoundary.Count == 0) return Plugin.Direction.InValid;
		var p2 = new Vector2(playerPos.X, playerPos.Z);
		// 每幀路徑：等同「篩出 localRadius 內的點、沒有就 InValid、再取最近距離」，不建清單與閉包。
		var leftDist = NearestWithin(data.LeftBoundary, p2, localRadius);
		var rightDist = NearestWithin(data.RightBoundary, p2, localRadius);
		if (leftDist < 0 || rightDist < 0) return Plugin.Direction.InValid;
		if (leftDist < warningDist && leftDist < rightDist) return Plugin.Direction.Right;
		if (rightDist < warningDist && rightDist < leftDist) return Plugin.Direction.Left;
		return Plugin.Direction.InValid;
	}

	// radius 內最近的點的 2D 距離；一個都沒有回 -1。
	private static float NearestWithin(List<TrackWaypoint> pts, Vector2 p2, float radius) {
		var best = -1f;
		foreach (var w in pts) {
			var d = Vector2.Distance(p2, new Vector2(w.X, w.Z));
			if (d < radius && (best < 0 || d < best)) best = d;
		}
		return best;
	}

	// 近距路線追蹤：找到當前最近路點後，取前方 ~15u 的路點作為目標方向（跳過短距擺動）
	public static Plugin.Direction GetPathDirection(ushort territory, Vector3 playerPos, float playerRot,
		float lookAheadDist = 15f, float angleThreshold = 12f) {
		var path = GetOrderedPath(territory);
		if (path.Count < 2) return Plugin.Direction.InValid;
		var fwd = new Vector2(MathF.Sin(playerRot), MathF.Cos(playerRot));
		var p2 = new Vector2(playerPos.X, playerPos.Z);

		// 找最近且在前方的路點索引（搜尋範圍放寬到 20u）
		var bestIdx = -1;
		var bestScore = float.MaxValue;
		for (var i = 0; i < path.Count; i++) {
			var toW = new Vector2(path[i].X - p2.X, path[i].Z - p2.Y);
			var dist = toW.Length();
			if (dist > 20f) continue;
			var dot = dist > 0 ? Vector2.Dot(fwd, toW / dist) : 0f;
			if (dot < 0.1f) continue;
			var score = dist - dot * 5f; // 近且在前方的優先
			if (score < bestScore) { bestScore = score; bestIdx = i; }
		}
		if (bestIdx < 0) return Plugin.Direction.InValid;

		// 從 bestIdx 往後走，找第一個累積路徑距離 >= lookAheadDist 的路點
		var accumulated = 0f;
		var targetIdx = bestIdx;
		for (var i = bestIdx + 1; i < path.Count; i++) {
			accumulated += Vector2.Distance(
				new Vector2(path[i - 1].X, path[i - 1].Z),
				new Vector2(path[i].X, path[i].Z));
			targetIdx = i;
			if (accumulated >= lookAheadDist) break;
		}
		if (targetIdx == bestIdx) return Plugin.Direction.InValid;

		var target = path[targetIdx];
		var toTarget = new Vector2(target.X - p2.X, target.Z - p2.Y);
		var len = toTarget.Length();
		if (len < 5f) return Plugin.Direction.InValid;
		var dotT = Vector2.Dot(fwd, toTarget / len);
		if (dotT < 0.2f) return Plugin.Direction.InValid;
		var cross = fwd.X * toTarget.Y - fwd.Y * toTarget.X;
		var angleDeg = MathF.Acos(Math.Clamp(dotT, -1f, 1f)) * 180f / MathF.PI;
		if (angleDeg < angleThreshold) return Plugin.Direction.InValid;
		return cross > 0 ? Plugin.Direction.Right : Plugin.Direction.Left;
	}

	// 找前方最近的確認好物件位置（記憶中），回傳 (方向, 距離)；無時回傳 InValid
	public static (Plugin.Direction dir, float dist) GetNearestMemoryGoodObjectAhead(
		ushort territory, Vector3 playerPos, float playerRot,
		ICollection<uint> goodDataIds, float maxDist = 40f) {
		if (!_db.TryGetValue(territory, out var data)) return (Plugin.Direction.InValid, 0f);
		var fwd = new Vector2(MathF.Sin(playerRot), MathF.Cos(playerRot));
		var p2 = new Vector2(playerPos.X, playerPos.Z);
		var best = (dir: Plugin.Direction.InValid, dist: float.MaxValue);
		foreach (var o in data.Objects) {
			if (!goodDataIds.Contains(o.DataId) || o.SeenCount < ConfirmCount) continue;
			var toObj = new Vector2(o.X - p2.X, o.Z - p2.Y);
			var dist = toObj.Length();
			if (dist > maxDist || dist < 3f) continue;
			var dot = Vector2.Dot(fwd, toObj / dist);
			if (dot < 0.3f) continue; // 必須在前方
			if (dist >= best.dist) continue;
			var cross = fwd.X * toObj.Y - fwd.Y * toObj.X;
			var angleDeg = MathF.Acos(Math.Clamp(dot, -1f, 1f)) * 180f / MathF.PI;
			if (angleDeg < 5f) continue; // 幾乎正前方，不需轉向
			best = (cross > 0 ? Plugin.Direction.Right : Plugin.Direction.Left, dist);
		}
		return best;
	}

	// 根據有序路徑計算實際路程進度
	// 回傳 (已行進%, 剩餘距離(u), 總長度(u))；無資料時回傳 default
	public static (float traveledPct, float remainingU, float totalU) GetTrackProgress(ushort territory, Vector3 playerPos) {
		var path = GetOrderedPath(territory);
		if (path.Count < 2) return default;

		var p2 = new Vector2(playerPos.X, playerPos.Z);

		// 總賽道長（3D，含高低差）
		var total = 0f;
		for (var i = 0; i < path.Count - 1; i++)
			total += Vector3.Distance(path[i].Position, path[i + 1].Position);
		// 路徑太短代表資料不完整，退回讓上層用 UI 百分比
		if (total < 200f) return default;

		// 找最近路點索引（用 2D 避免高低差誤導）
		var bestIdx = 0;
		var bestDist = float.MaxValue;
		for (var i = 0; i < path.Count; i++) {
			var d = Vector2.Distance(p2, new Vector2(path[i].X, path[i].Z));
			if (d < bestDist) { bestDist = d; bestIdx = i; }
		}

		// 累加已行進距離（3D）
		var traveled = 0f;
		for (var i = 0; i < bestIdx; i++)
			traveled += Vector3.Distance(path[i].Position, path[i + 1].Position);

		return (traveled / total * 100f, total - traveled, total);
	}

	public static TrackData? GetData(ushort territory) => _db.TryGetValue(territory, out var d) ? d : null;
	public static void Clear(ushort territory) { _db.Remove(territory); _pathCache.Remove(territory); Save(); }
	public static string SavePath => _savePath;
}
