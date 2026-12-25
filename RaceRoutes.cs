using System;
using System.IO;
using System.Numerics;

namespace LatihasChocobo;

// 本檔假設與契約：
// - 純計算，不碰 Dalamud／遊戲（離線探針直接編進來）；每幀不配置，陣列在載入或開賽時配好。
// - 路線＝Saucy 上游車道路線（BSD-3，見 THIRD-PARTY-NOTICES），由 make_routes.py 轉成內嵌的 ChocoboRoutes.bin。
// - 車道依橫向順序排列，各是一條起跑到終點的跑法線，點距約 1.1 米。
// - 比賽中只能左右移動、前進方向由賽道決定，所以轉向只控制「離目標車道線多遠」。

internal sealed class RouteLane(Vector3[] points) {
	public readonly Vector3[] P = points;
	public readonly float[] Cum = Accumulate(points);

	private static float[] Accumulate(Vector3[] p) {
		var c = new float[p.Length];
		for (var i = 1; i < p.Length; i++) c[i] = c[i - 1] + Flat(p[i] - p[i - 1]).Length();
		return c;
	}

	internal static Vector2 Flat(Vector3 v) => new(v.X, v.Z);
}

internal sealed class RouteTrack(ushort territory, RouteLane[] lanes) {
	public readonly ushort Territory = territory;
	public readonly RouteLane[] Lanes = lanes;

	// 起跑區（Saucy 的 NoSteerAreas）：大家擠在閘門前，不照路線轉向。
	public bool InNoSteerArea(Vector3 p) {
		var (center, radius) = Territory switch {
			389 => (new Vector2(481.857f, 106.336f), 30f),
			390 => (new Vector2(-96.814f, 695.907f), 50f),
			391 => (new Vector2(242.191f, 31.218f), 30f),
			_ => (Vector2.Zero, 0f),
		};
		return Vector2.Distance(RouteLane.Flat(p), center) < radius;
	}
}

internal static class RaceRoutes {
	/// <summary>解析 ChocoboRoutes.bin；格式不對擲 InvalidDataException。</summary>
	public static RouteTrack[] Parse(Stream s) {
		using var r = new BinaryReader(s);
		if (r.ReadUInt32() != 0x3152434C) throw new InvalidDataException("不是 LCR1 路線檔");
		var tracks = new RouteTrack[r.ReadByte()];
		for (var t = 0; t < tracks.Length; t++) {
			var territory = r.ReadUInt16();
			var lanes = new RouteLane[r.ReadByte()];
			var origin = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
			for (var l = 0; l < lanes.Length; l++) {
				var pts = new Vector3[r.ReadUInt16()];
				for (var i = 0; i < pts.Length; i++)
					pts[i] = origin + new Vector3(r.ReadInt16(), r.ReadInt16(), r.ReadInt16()) * 0.05f;
				if (pts.Length < 2) throw new InvalidDataException($"區域 {territory} 車道 {l} 點數不足");
				lanes[l] = new RouteLane(pts);
			}
			if (lanes.Length < 2) throw new InvalidDataException($"區域 {territory} 車道不足");
			tracks[t] = new RouteTrack(territory, lanes);
		}
		return tracks;
	}
}

/// <summary>
/// 沿內建車道跑：每條車道追蹤最近點（只在上次位置附近找，處理賽道自己交叉的高架段），
/// 每 0.25 秒挑「到前方 40 米處最短」的車道當目標（彎道內側），再用預測的橫向偏差決定按左或右。
/// </summary>
internal sealed class RouteFollower {
	public const float LookAheadMin = 4f, LookAheadSec = 0.45f, DeadBand = 0.5f, CoastSec = 0.6f;
	public const float LaneEvalAhead = 40f, LaneEvalSec = 0.25f, LaneSwitchGain = 1f, StraightSpread = 1.5f, LateralCost = 0.5f, LaneHoldSec = 2f;
	// 最近點離玩家超過這個距離＝跟丟（車道分布在整個路寬，遠側車道本來就隔 20～50 米）。
	public const float LostDist = 40f;
	private const int Back = 15, Forward = 60;

	private RouteTrack? _track;
	private int[] _idx = [];
	private float[] _len = [];
	private float _lastErr = float.NaN, _errRate, _lastAt = -1, _evalAt = -1, _changedAt = -100;
	public int Target = -1;
	public int LaneChanges, Reacquires, ErrSamples;
	public float ErrSum;

	public RouteTrack? Track => _track;

	/// <summary>該車道目前追蹤到的點索引；-1＝跟丟。</summary>
	public int IndexOf(int lane) => _idx[lane];

	/// <summary>開賽時呼叫（null＝不沿路線跑）；只在這裡配置。</summary>
	public void Reset(RouteTrack? track) {
		_track = track;
		var n = track?.Lanes.Length ?? 0;
		if (_idx.Length != n) {
			_idx = new int[n];
			_len = new float[n];
		}
		Array.Fill(_idx, -1);
		_lastErr = float.NaN;
		_errRate = 0;
		_lastAt = _evalAt = -1;
		_changedAt = -100;
		Target = -1;
		LaneChanges = Reacquires = ErrSamples = 0;
		ErrSum = 0;
	}

	/// <summary>回 +1＝往右、-1＝往左、0＝不動。<paramref name="progress"/>＝任務清單進度（-1＝不知道），只用來跟丟後重找。</summary>
	public int Decide(Vector3 pos, float progress, float speed, float now, out float err) {
		err = 0;
		var t = _track;
		if (t == null) return 0;
		for (var l = 0; l < t.Lanes.Length; l++) TrackLane(l, pos, progress);
		if (t.InNoSteerArea(pos)) return 0;
		if (Target < 0 || _idx[Target] < 0 || now - _evalAt >= LaneEvalSec) {
			ChooseLane(pos, now);
			_evalAt = now;
		}
		if (Target < 0 || _idx[Target] < 0) return 0;
		var lane = t.Lanes[Target];
		var n = lane.P.Length;
		var k = Advance(lane, _idx[Target], MathF.Max(LookAheadMin, speed * LookAheadSec));
		var tan = RouteLane.Flat(lane.P[Math.Min(k + 3, n - 1)] - lane.P[Math.Max(Math.Min(k, n - 4), 0)]);
		if (tan.LengthSquared() < 1e-4f) return 0;
		tan = Vector2.Normalize(tan);
		var rel = RouteLane.Flat(lane.P[k] - pos);
		// 與 Plugin.GetTargetSide 同號：外積 > 0＝目標在右邊。
		err = tan.X * rel.Y - tan.Y * rel.X;
		var dt = _lastAt < 0 ? 0 : now - _lastAt;
		if (float.IsNaN(_lastErr) || dt is <= 0 or > 0.3f) _errRate = 0;
		else _errRate = _errRate * 0.7f + (err - _lastErr) / dt * 0.3f;
		_lastErr = err;
		_lastAt = now;
		ErrSum += MathF.Abs(err);
		ErrSamples++;
		var predicted = err + _errRate * CoastSec;
		return predicted > DeadBand ? 1 : predicted < -DeadBand ? -1 : 0;
	}

	/// <summary>只更新各車道的追蹤點（不轉向的幀也要叫，LateralSpanAt 才不會用到落後的點）。</summary>
	public void UpdateTracking(Vector3 pos, float progress) {
		var t = _track;
		if (t == null) return;
		for (var l = 0; l < t.Lanes.Length; l++) TrackLane(l, pos, progress);
	}

	/// <summary>
	/// 各車道在 <paramref name="at"/> 附近（追蹤點往前 Forward 個點內）的點，換成以 <paramref name="origin"/>、車頭 <paramref name="fwd"/>
	/// 為準的橫向（右為正，同 Plugin.EvalSide），回最左與最右；找得到的車道不到 2 條＝false（不知道賽道寬）。
	/// </summary>
	public bool LateralSpanAt(Vector3 at, Vector3 origin, Vector2 fwd, out float min, out float max) {
		min = float.MaxValue;
		max = float.MinValue;
		var t = _track;
		if (t == null) return false;
		var found = 0;
		for (var l = 0; l < t.Lanes.Length; l++) {
			var i = _idx[l];
			if (i < 0) continue;
			var lane = t.Lanes[l];
			var j = Nearest(lane, at, i, i + Forward, out var d2);
			if (d2 > LostDist * LostDist) continue;
			var q = lane.P[j];
			var lat = fwd.X * (q.Z - origin.Z) - fwd.Y * (q.X - origin.X);
			min = MathF.Min(min, lat);
			max = MathF.Max(max, lat);
			found++;
		}
		return found >= 2;
	}

	private void TrackLane(int l, Vector3 pos, float progress) {
		var lane = _track!.Lanes[l];
		var n = lane.P.Length;
		var i = _idx[l];
		if (i >= 0) {
			var near = Nearest(lane, pos, i - Back, i + Forward, out var d2);
			if (d2 <= LostDist * LostDist) {
				_idx[l] = near;
				return;
			}
		}
		// 跟丟（或剛開賽）：在任務清單進度對應的那一段找；進度不知道就找開頭 15%。
		var span = n * 15 / 100;
		var center = progress >= 0 ? (int)(progress / 100f * (n - 1)) : span / 2;
		var found = Nearest(lane, pos, center - span, center + span, out var fd2);
		var ok = fd2 <= 4 * LostDist * LostDist;
		if (ok && i >= 0 && l == Target) Reacquires++;
		_idx[l] = ok ? found : -1;
	}

	// 高度差超過 3 米的點加重懲罰：賽道交叉處上下層水平距離很近。
	internal static int Nearest(RouteLane lane, Vector3 pos, int lo, int hi, out float bestD2) {
		lo = Math.Max(lo, 0);
		hi = Math.Min(hi, lane.P.Length - 1);
		var best = lo;
		bestD2 = float.MaxValue;
		for (var j = lo; j <= hi; j++) {
			var d = lane.P[j] - pos;
			var d2 = d.X * d.X + d.Z * d.Z + (MathF.Abs(d.Y) > 3f ? 400f : 0f);
			if (d2 < bestD2) {
				bestD2 = d2;
				best = j;
			}
		}
		return best;
	}

	private static int Advance(RouteLane lane, int from, float dist) {
		var goal = lane.Cum[from] + dist;
		var k = from;
		while (k < lane.P.Length - 1 && lane.Cum[k] < goal) k++;
		return k;
	}

	private void ChooseLane(Vector3 pos, float now) {
		var t = _track!;
		var m = t.Lanes.Length / 2;
		if (_idx[m] < 0) {
			Target = NearestLane(pos);
			return;
		}
		var mid = t.Lanes[m];
		var gate = mid.P[Advance(mid, _idx[m], LaneEvalAhead)];
		float min = float.MaxValue, max = float.MinValue;
		var best = -1;
		for (var l = 0; l < t.Lanes.Length; l++) {
			_len[l] = float.NaN;
			var i = _idx[l];
			if (i < 0) continue;
			var lane = t.Lanes[l];
			var e = Nearest(lane, gate, i, i + 3 * Forward, out _);
			_len[l] = lane.Cum[e] - lane.Cum[i] + LateralCost * RouteLane.Flat(lane.P[i] - pos).Length();
			if (_len[l] < min) {
				min = _len[l];
				best = l;
			}
			max = MathF.Max(max, _len[l]);
		}
		if (best < 0) {
			Target = -1;
			return;
		}
		if (Target < 0 || _idx[Target] < 0 || float.IsNaN(_len[Target])) {
			Target = NearestLane(pos);
			return;
		}
		// 直路（各車道長度差不多）維持目前車道；彎道才換到明顯較短的那條，換完至少維持 LaneHoldSec（車道線彼此交錯，不擋會來回跳）。
		if (max - min >= StraightSpread && best != Target && _len[best] < _len[Target] - LaneSwitchGain && now - _changedAt >= LaneHoldSec) {
			Target = best;
			LaneChanges++;
			_changedAt = now;
		}
	}

	private int NearestLane(Vector3 pos) {
		var best = -1;
		var bestD = float.MaxValue;
		for (var l = 0; l < _idx.Length; l++) {
			if (_idx[l] < 0) continue;
			var d = RouteLane.Flat(_track!.Lanes[l].P[_idx[l]] - pos).LengthSquared();
			if (d < bestD) {
				bestD = d;
				best = l;
			}
		}
		return best;
	}
}
