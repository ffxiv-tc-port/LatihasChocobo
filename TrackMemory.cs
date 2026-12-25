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
			fixes += d.Objects.RemoveAll(o => o is null);
			fixes += d.Waypoints.RemoveAll(w => w is null);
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

	public static TrackData? GetData(ushort territory) => _db.TryGetValue(territory, out var d) ? d : null;
	public static void Clear(ushort territory) { _db.Remove(territory); _pathCache.Remove(territory); Save(); }

	/// <summary>清空所有賽道（含這一場還沒存的紀錄）並寫檔。</summary>
	public static void ClearAll() {
		_db.Clear();
		_pathCache.Clear();
		_curObjs.Clear();
		_curWps.Clear();
		Save();
	}
	public static string SavePath => _savePath;
}
