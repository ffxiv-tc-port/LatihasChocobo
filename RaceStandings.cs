using System;
using System.Numerics;

namespace LatihasChocobo;

// 本檔假設與契約：
// - 純計算，不碰 Dalamud／遊戲（離線探針直接編進來）；只存 EntityId 與路線點索引（值），不存物件或指標；Project 不配置。
// - 投影到內建路線的一條車道（呼叫端給中間車道），沿線距離＝最近點的累積長度；車道之間是平行的跑法線，
//   比遠近用的誤差只有彎道內外側那幾米，所以結果是「推算」。
// - 每個 id 從上次的點附近找（賽道自己交叉的高架段不會跳層）；跟丟或剛出現才在 hint 附近找。

internal sealed class RouteProjector {
	public const int Capacity = 16;
	private const int Back = 15, Forward = 120;

	private RouteLane? _lane;
	private readonly uint[] _ids = new uint[Capacity];
	private readonly int[] _idx = new int[Capacity];
	private readonly long[] _seen = new long[Capacity];
	private long _pass;

	public RouteLane? Lane => _lane;
	public int PointCount => _lane?.P.Length ?? 0;

	public void Reset(RouteLane? lane) {
		_lane = lane;
		Array.Clear(_ids);
		Array.Fill(_idx, -1);
		Array.Clear(_seen);
		_pass = 0;
	}

	/// <summary>每輪快照開頭呼叫一次：這一輪沒出現的 id 之後可以被新 id 頂替。</summary>
	public void BeginPass() => _pass++;

	/// <summary>
	/// 回沿線距離（米）；-1＝沒有路線或投影不到。<paramref name="hint"/>＝跟丟時在哪個點附近找（-1＝開頭），
	/// 找的範圍是前後 <paramref name="spanPct"/>% 的點。
	/// </summary>
	public float Project(uint id, Vector3 pos, int hint, int spanPct, out int index) {
		index = -1;
		var lane = _lane;
		if (lane == null) return -1;
		var slot = Slot(id);
		var i = _idx[slot];
		if (i >= 0) {
			var near = RouteFollower.Nearest(lane, pos, i - Back, i + Forward, out var d2);
			if (d2 <= RouteFollower.LostDist * RouteFollower.LostDist) index = near;
		}
		if (index < 0) {
			var span = lane.P.Length * spanPct / 100;
			var center = hint >= 0 ? hint : span / 2;
			var found = RouteFollower.Nearest(lane, pos, center - span, center + span, out var fd2);
			if (fd2 <= 4 * RouteFollower.LostDist * RouteFollower.LostDist) index = found;
		}
		_idx[slot] = index;
		return index < 0 ? -1 : lane.Cum[index];
	}

	private int Slot(uint id) {
		var free = 0;
		for (var s = 0; s < Capacity; s++) {
			if (_ids[s] == id) {
				_seen[s] = _pass;
				return s;
			}
			if (_seen[s] < _seen[free]) free = s;
		}
		_ids[free] = id;
		_idx[free] = -1;
		_seen[free] = _pass;
		return free;
	}
}
