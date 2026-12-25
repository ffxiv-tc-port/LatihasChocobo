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
	// 實機單純跳躍（含伺服器延遲）最高點都在 2.05 秒內；更晚的是跳上坡或台子再掉下來，拿來校正會把起跳距離拉長到撞上陷阱。
	public const float CalibrateMaxPeakSec = 2.2f;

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

	/// <summary>可以拿來校正峰值時間與高度：真的跳起來過，且最高點時間像單純跳躍（≤ <see cref="CalibrateMaxPeakSec"/>）。</summary>
	public bool Calibratable => Lifted && PeakSec is > 0.1f and <= CalibrateMaxPeakSec;
}

/// <summary>
/// 起跳閘門（純計算，離線探針直接編這支）：每幀餵高度，回「現在按跳躍會不會白按」。只決定這一幀按不按，不碰送鍵／直送本身。
/// 契約：人還在空中按跳躍遊戲不起跳；實機上 Y 正在往下掉時按下的跳躍從沒離地過（連跳第二下、高台前的下坡）⇒ 延到落地／Y 穩定再按。
/// 空中＝自己上一跳離地過（高出 <see cref="JumpArc.LiftMin"/>）且還沒落地；落地＝下降過之後垂直速度回到 -<see cref="SettleVy"/> 以上，
/// 或比下降中最低值回升 <see cref="LandRise"/>（落在下坡上）。只升不降（上坡）最多當 <see cref="AirMaxTicks"/> 的空中。
/// </summary>
internal sealed class JumpGate {
	public const float DescendVy = 1.0f, SettleVy = 0.3f, LandRise = 1.0f;
	// 垂直速度平滑的時間常數；兩幀相隔超過 GapResetTicks（暫停、切走）就把速度歸零重算。
	public const long SmoothTicks = 1_000_000L, GapResetTicks = 5_000_000L, AirMaxTicks = 25_000_000L;
	// 陷阱只因「正在下降」最多延這麼久就照按（可能只是下坡、按了也許有效）；空中則一直等（空中按＝白按還佔掉這個陷阱）。
	public const long TrapDescendMaxTicks = 5_000_000L;

	public enum Hold { None, Airborne, Descending }

	private long _lastT, _jumpAt;
	private float _lastY, _vy, _vyMin, _jumpY0;
	private bool _has, _air, _lifted, _fell;

	/// <summary>平滑後的垂直速度（u/s，往上為正）。</summary>
	public float Vy => _vy;

	public void Reset() {
		_has = _air = false;
		_vy = 0f;
	}

	public void Update(long now, float y) {
		if (_has) {
			var dt = now - _lastT;
			if (dt <= 0) return;
			if (dt > GapResetTicks) _vy = 0f;
			else _vy += ((y - _lastY) * 10_000_000f / dt - _vy) * dt / (float)(SmoothTicks + dt);
		}
		_has = true;
		_lastT = now;
		_lastY = y;
		if (!_air) return;
		if (now - _jumpAt > AirMaxTicks) {
			_air = false;
			return;
		}
		if (!_lifted) {
			if (y > _jumpY0 + JumpArc.LiftMin) _lifted = true;
			else if (now - _jumpAt > JumpArc.LiftWindowMaxTicks) _air = false;
			return;
		}
		if (!_fell) {
			if (_vy < -DescendVy) {
				_fell = true;
				_vyMin = _vy;
			}
			return;
		}
		if (_vy < _vyMin) _vyMin = _vy;
		if (_vy >= -SettleVy || _vy >= _vyMin + LandRise) _air = false;
	}

	/// <summary>真的按下跳躍那一幀呼叫。</summary>
	public void OnJump(long now, float y) {
		_air = true;
		_lifted = _fell = false;
		_jumpAt = now;
		_jumpY0 = y;
	}

	public Hold Check() => _air && _lifted ? Hold.Airborne : _vy < -DescendVy ? Hold.Descending : Hold.None;

	/// <summary>已經延了 <paramref name="waited"/>（100 奈秒刻度）之後這一幀還要不要等。</summary>
	public static bool KeepWaiting(Hold hold, bool isTrap, long waited) =>
		hold != Hold.None && !(isTrap && hold == Hold.Descending && waited >= TrapDescendMaxTicks);
}
