namespace LatihasChocobo;

/// <summary>
/// 一次跳躍的高度軌跡（純計算，離線探針直接編這支）。時間是 100 奈秒刻度，y 是玩家座標高度。
/// 契約：賽鳥跳躍由伺服器處理（遊戲只送指令 0x10），按下後要等連線來回才離地 ⇒ 不用「按下後固定秒數 Y 沒升高」判落地；
/// 離地＝升高過 <see cref="PeakMin"/> 且之後真的下降（落地或掉回 <see cref="FallMin"/>）；只升不降的上坡不算離地、不拿來校正。
/// </summary>
internal sealed class JumpArc {
	public const float LiftMin = 0.3f, PeakMin = 0.5f, FallMin = 0.3f, RisingMin = 0.05f;
	// 按下後這麼久還沒升高 LiftMin＝沒離地，但截止時最高點還在更新（RisingTicks 內）就延長到 LiftWindowMaxTicks（伺服器晚回的起跳）；
	// 落地判定至少等 MinTicks；Timeout 秒還沒回到起跳高度就結束這一筆。
	public const long LiftWindowTicks = 10_000_000L, LiftWindowMaxTicks = 15_000_000L, RisingTicks = 1_000_000L;
	public const long MinTicks = 3_000_000L, TimeoutTicks = 40_000_000L;

	public enum Outcome { Pending, Landed, NoLift, Timeout, Superseded }

	private long _start, _peakAt, _liftAt;
	private float _y0, _peak, _low;
	private bool _lifted;

	public Outcome Result { get; private set; }

	public void Begin(long now, float y) {
		_start = _peakAt = now;
		_liftAt = 0;
		_y0 = _peak = _low = y;
		_lifted = false;
		Result = Outcome.Pending;
	}

	/// <summary>每幀餵一次；回 Pending 以外＝這一筆結束（之後讀下面的量）。</summary>
	public Outcome Update(long now, float y) {
		if (Result != Outcome.Pending) return Result;
		if (y > _peak) {
			_peak = _low = y;
			_peakAt = now;
		} else if (y < _low) {
			_low = y;
		}
		if (!_lifted && y > _y0 + LiftMin) {
			_lifted = true;
			_liftAt = now;
		}
		var t = now - _start;
		if (_lifted && t > MinTicks && y <= _y0 + LiftMin) Result = Outcome.Landed;
		else if (!_lifted && t > LiftWindowTicks && !(t <= LiftWindowMaxTicks && _peak > _y0 + RisingMin && now - _peakAt <= RisingTicks)) Result = Outcome.NoLift;
		else if (t > TimeoutTicks) Result = Outcome.Timeout;
		return Result;
	}

	/// <summary>還沒結束就開始下一跳：這一筆以目前量到的為準結束。</summary>
	public void Supersede() {
		if (Result == Outcome.Pending) Result = Outcome.Superseded;
	}

	/// <summary>按下到第一次高出起跳點 LiftMin 的秒數；沒升高過＝-1。</summary>
	public float LiftSec => _lifted ? (_liftAt - _start) / 10_000_000f : -1f;

	public float PeakSec => (_peakAt - _start) / 10_000_000f;

	public float PeakHeight => _peak - _y0;

	/// <summary>最高點之後掉了多少（上坡只升不降＝0）。</summary>
	public float Fall => _peak - _low;

	/// <summary>真的跳起來過：高過 PeakMin、之後落地或下降 FallMin 以上。</summary>
	public bool Lifted => PeakHeight > PeakMin && (Result == Outcome.Landed || Fall >= FallMin);
}
