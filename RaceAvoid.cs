using System;

namespace LatihasChocobo;

/// <summary>
/// 閃陷阱與撿東西的純計算（不碰遊戲狀態，離線探針直接編這支）。座標一律是玩家視角：fwd＝沿車頭的前方距離、
/// lat＝橫向偏移（右為正，和 Plugin.GetTargetSide 的外積同號）。
/// 假設（離線無法量）：轉向角速度 YawRate、陷阱與寶箱的判定半徑；偏保守取值，實機 log 的 [Avoid] 行用來校正。
/// </summary>
internal static class RaceAvoid {
	// 低於這個速度都用它算（起跑、體力 0 的慢速），免得除以接近 0。
	public const float MinSpeed = 3f;
	// 從偵測到按下轉向鍵到車頭開始轉的反應時間（送鍵間隔、物件表更新、遊戲輸入延遲）。
	public const float ReactSec = 0.4f;
	// 持續轉向時車頭的角速度（弧度／秒）。
	public const float YawRate = 0.8f;
	// 陷阱判定：離車頭線橫向小於此值才算擋路，需要閃；閃開後再多走 ExitMargin 才放手（避免路線把車拉回陷阱）。
	public const float SlowTrapClearance = 4f, StunTrapClearance = 4f, ObstacleClearance = 4.5f, MoverClearance = 5.5f, ExitMargin = 1.5f;
	public const float TriggerMin = 10f, TriggerMax = 36f;
	// 撿東西：橫向在 PickHalfWidth 內直走就會撞到；超過 MaxDetour 不為它改道。
	public const float PickHalfWidth = 2f, MaxDetour = 8f;
	// 跳過紅陷阱：最高點對準陷阱；至少提前這麼多秒／公尺（太晚＝還沒離地就撞到）。
	public const float JumpMinLeadSec = 0.5f, JumpMinLeadMeters = 1.5f;
	// 跳躍校正的出廠值與清除紀錄的回填值：實機計入校正的單純跳躍（最高點 2.2 秒內）中位數。
	public const float MeasuredPeakSec = 1.29f, MeasuredPeakHeight = 1.4f;

	// 全寬陷阱排：前後 RowDepth 內的地面陷阱算同一排；扣掉判定半徑後最寬的空隙小於 MinGap＝鑽不過去，改跳。
	// 賽道寬＝內建車道最左到最右再各加 EdgeMargin（實機有陷阱與玩家位置在最外側車道外約 2 米，取保守值）。
	public const float RowDepth = 3f, MinGap = 1.5f, EdgeMargin = 1.5f;
	// 直線連續陷阱：相鄰間距不超過 max(ChainMinSpacing, 速度×2×峰值時間)（一跳落地前就到下一個）、橫向差 ≤ ChainLatTol。
	// 貼哪一邊：預設左（使用者指定）；右側比左側寬出 ChainSideBias 以上才貼右（陷阱排在左半邊時）。
	public const float ChainMinSpacing = 25f, ChainMaxSpacing = 45f, ChainLatTol = 2.5f, ChainSideBias = 1.5f;
	public const int MaxRowTraps = 16;

	public readonly record struct TrapSeen(float Fwd, float Lat, float R);

	public enum Pick { Ignore, Hold, Left, Right }

	/// <summary>地面陷阱（紫減速、紅眩暈）：可以跳過；障礙怪物會動，不列入全寬排與連續段。</summary>
	public static bool IsGroundTrap(uint baseId) => baseId is 2005039 or 2005040;

	/// <summary>
	/// 從 <paramref name="first"/>（最近的擋路陷阱）往前找直線連續的陷阱，依前方距離寫進 <paramref name="chain"/>，回個數（含第一個）。
	/// 每次取「比上一個遠、間距在 <paramref name="maxSpacing"/> 內、橫向差 ≤ ChainLatTol」中最近的一個。
	/// </summary>
	public static int FindChain(ReadOnlySpan<TrapSeen> traps, int first, float maxSpacing, Span<int> chain) {
		if (first < 0 || first >= traps.Length || chain.Length == 0) return 0;
		chain[0] = first;
		var n = 1;
		var cur = traps[first];
		while (n < chain.Length) {
			var best = -1;
			for (var i = 0; i < traps.Length; i++) {
				var t = traps[i];
				var gap = t.Fwd - cur.Fwd;
				if (gap <= RowDepth || gap > maxSpacing || MathF.Abs(t.Lat - cur.Lat) > ChainLatTol) continue;
				if (best < 0 || t.Fwd < traps[best].Fwd) best = i;
			}
			if (best < 0) break;
			chain[n++] = best;
			cur = traps[best];
		}
		return n;
	}

	/// <summary>連續段判定用的最大間距：速度×2×峰值時間（約一跳的滯空距離），夾在 ChainMinSpacing～ChainMaxSpacing。</summary>
	public static float ChainSpacing(float speed, float peakTime) =>
		Math.Clamp(MathF.Max(speed, MinSpeed) * 2f * Math.Clamp(peakTime, 0.25f, 2f), ChainMinSpacing, ChainMaxSpacing);

	/// <summary>
	/// <paramref name="first"/> 所在那一排（前後 RowDepth 內）在賽道 [left, right] 裡扣掉各陷阱 [橫向−R, 橫向+R] 後最寬的空隙。
	/// 回 true＝空隙 &lt; MinGap（全寬）；<paramref name="members"/>＝這排幾個陷阱。
	/// </summary>
	public static bool IsFullWidthRow(ReadOnlySpan<TrapSeen> traps, int first, float left, float right, out float gap, out int members) {
		gap = right - left;
		members = 0;
		if (first < 0 || first >= traps.Length || right <= left) return false;
		Span<float> lo = stackalloc float[MaxRowTraps], hi = stackalloc float[MaxRowTraps];
		var f0 = traps[first].Fwd;
		for (var i = 0; i < traps.Length && members < MaxRowTraps; i++) {
			var t = traps[i];
			if (MathF.Abs(t.Fwd - f0) > RowDepth) continue;
			// 依左端插入排序（最多 16 個）。
			var k = members++;
			while (k > 0 && lo[k - 1] > t.Lat - t.R) {
				lo[k] = lo[k - 1];
				hi[k] = hi[k - 1];
				k--;
			}
			lo[k] = t.Lat - t.R;
			hi[k] = t.Lat + t.R;
		}
		gap = WidestGap(lo[..members], hi[..members], left, right);
		return gap < MinGap;
	}

	/// <summary>[left, right] 扣掉依左端排序的區間後最寬的空隙寬度。</summary>
	public static float WidestGap(ReadOnlySpan<float> lo, ReadOnlySpan<float> hi, float left, float right) {
		var best = 0f;
		var edge = left;
		for (var i = 0; i < lo.Length; i++) {
			if (lo[i] > edge) best = MathF.Max(best, MathF.Min(lo[i], right) - edge);
			edge = MathF.Max(edge, hi[i]);
			if (edge >= right) return best;
		}
		return MathF.Max(best, right - edge);
	}

	/// <summary>陷阱判定半徑；非陷阱回 0。</summary>
	public static float Clearance(uint baseId) => baseId switch {
		2005039 => SlowTrapClearance,
		2005040 => StunTrapClearance,
		3595 => ObstacleClearance,
		3596 => MoverClearance,
		_ => 0f,
	};

	/// <summary>持續轉向、橫向移動 <paramref name="lateral"/> 公尺要幾秒（小角度近似 √(2L/(vω))，上限 3 秒）。</summary>
	public static float ShiftSeconds(float speed, float lateral) {
		if (lateral <= 0f) return 0f;
		var v = MathF.Max(speed, MinSpeed);
		return MathF.Min(MathF.Sqrt(2f * lateral / (v * YawRate)), 3f);
	}

	/// <summary>
	/// 開始閃的距離：目前速度 ×（反應＋橫移所需時間）；不低於 <paramref name="floorMeters"/>（舊版的固定距離，只加不減）。
	/// <paramref name="lateralNeed"/>＝還要橫移多少才能離開判定範圍。
	/// </summary>
	public static float TrapTrigger(float speed, float lateralNeed, float floorMeters) {
		var v = MathF.Max(speed, MinSpeed);
		return Math.Clamp(MathF.Max(floorMeters, v * (ReactSec + ShiftSeconds(speed, lateralNeed))), TriggerMin, TriggerMax);
	}

	/// <summary>
	/// 起跳距離：讓最高點落在陷阱上（<paramref name="peakTime"/>＝按下到最高點的秒數）。舊版 max(14 米, …)
	/// 在低速會比整段滯空距離還遠，落地時陷阱還沒到。
	/// </summary>
	public static float JumpLead(float speed, float peakTime, float slopeFactor) {
		var v = MathF.Max(speed, MinSpeed);
		var lead = v * Math.Clamp(peakTime, 0.25f, 2f) * (1f + slopeFactor);
		return MathF.Max(lead, MathF.Max(JumpMinLeadMeters, v * JumpMinLeadSec));
	}

	// 紫減速（全寬排或連續段才跳）：按下後約這麼多秒抵達。照最高點對準起跳的話，坡上加上整排的前後深度會在排尾落地吃到加重。
	public const float SlowTrapLeadSec = 0.7f;

	/// <summary>跳紫減速的起跳距離：目前速度 × <see cref="SlowTrapLeadSec"/>，下限同 <see cref="JumpLead"/>。</summary>
	public static float SlowTrapLead(float speed) {
		var v = MathF.Max(speed, MinSpeed);
		return MathF.Max(v * SlowTrapLeadSec, MathF.Max(JumpMinLeadMeters, v * JumpMinLeadSec));
	}

	/// <summary>
	/// 要不要為好物件（寶箱、增益點）改道：橫向在判定內直走；改得來才轉（時間夠橫移）；否則不管。
	/// <paramref name="locked"/>＝已鎖定的目標：只在反應時間內才放棄（速度讀數逐幀跳動，不再用橫移時間判）；<paramref name="holding"/>＝上一幀在直走：
	/// 放寬 <see cref="HoldSlack"/> 才改回轉向（遠處車頭微晃就讓橫向正負翻轉，舊版 0.3 秒內左→直→右）。
	/// </summary>
	public static Pick PickUp(float fwd, float lat, float speed, float reach, bool locked = false, bool holding = false) {
		if (fwd <= 0f || fwd > reach) return Pick.Ignore;
		var a = MathF.Abs(lat);
		if (a <= PickHalfWidth + (holding ? HoldSlack(fwd) : 0f)) return Pick.Hold;
		if (a > MaxDetour) return Pick.Ignore;
		var avail = fwd / MathF.Max(speed, MinSpeed) - ReactSec;
		if (avail < (locked ? 0f : ShiftSeconds(speed, a - PickHalfWidth))) return Pick.Ignore;
		return lat > 0f ? Pick.Right : Pick.Left;
	}

	/// <summary>直走中的橫向放寬量：約等於車頭偏 4.5° 在該距離造成的橫向，夾 0.5～3 米（越近越嚴）。</summary>
	public static float HoldSlack(float fwd) => Math.Clamp(fwd * 0.08f, 0.5f, 3f);

	/// <summary>點 (px,pz) 到線段 (ax,az)-(bx,bz) 的距離（水平面）。</summary>
	public static float SegmentDistance(float ax, float az, float bx, float bz, float px, float pz) {
		var dx = bx - ax;
		var dz = bz - az;
		var len2 = dx * dx + dz * dz;
		var t = len2 > 1e-6f ? Math.Clamp(((px - ax) * dx + (pz - az) * dz) / len2, 0f, 1f) : 0f;
		var cx = ax + t * dx - px;
		var cz = az + t * dz - pz;
		return MathF.Sqrt(cx * cx + cz * cz);
	}

	/// <summary>去撿 (bx,bz) 的路上（玩家 → 物件）會不會擦過判定半徑 <paramref name="clearance"/> 的陷阱 (tx,tz)。</summary>
	public static bool PathBlocked(float px, float pz, float bx, float bz, float tx, float tz, float clearance) =>
		SegmentDistance(px, pz, bx, bz, tx, tz) < clearance + 0.5f;

	/// <summary>寶箱類（掉道具）：持有要留著的道具時撿到的會被吞掉，不為它改道。其他好物件（加速、體力）一律撿。</summary>
	public static bool WantsDetour(uint baseId, int heldItemId) =>
		baseId is not (2005024 or 2005025) || heldItemId <= 0 || !RaceTactics.IsKeeper(heldItemId);

	public static string KindName(uint baseId) => baseId switch {
		2005024 => "黃寶箱",
		2005025 => "藍寶箱",
		2005038 => "藍加速",
		2005041 => "綠體力",
		3597 => "特殊NPC",
		2005039 => "紫減速",
		2005040 => "紅眩暈",
		3595 => "障礙怪物",
		3596 => "移動障礙怪物",
		_ => "?",
	};
}

/// <summary>
/// 位置差分測速：距上一個取樣點滿 <see cref="SampleTicks"/> 才算一次並換起點。
/// 不可每幀覆寫起點再丟掉太短的間隔：高幀率下每幀都不到門檻，數值只在卡頓幀更新，會凍結數十秒且偏低。
/// </summary>
internal sealed class SpeedMeter {
	public const long SampleTicks = 1_000_000L;
	private System.Numerics.Vector3 _pos;
	private long _ticks;

	public float Speed { get; private set; }

	public void Sample(System.Numerics.Vector3 pos, long nowTicks) {
		if (_ticks != 0 && nowTicks - _ticks < SampleTicks) return;
		if (_ticks != 0) Speed = System.Numerics.Vector3.Distance(pos, _pos) / ((nowTicks - _ticks) / 10_000_000f);
		_pos = pos;
		_ticks = nowTicks;
	}
}
