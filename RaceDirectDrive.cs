// 部分做法（hook 賽鳥 director 的 HandleInput；以它送出的指令值認函式版面）取自 Saucy（Puni.sh，BSD 3-Clause），
// HandleInput 呼叫點特徵碼取自 FFXIVClientStructs（MIT）；來源版本與授權全文見 THIRD-PARTY-NOTICES.md。
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Game;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.System.Input;

namespace LatihasChocobo;

/// <summary>
/// 加速／轉向／跳躍改由遊戲自己的 HandleInput 處理（不送鍵、不需前景）。決策層照舊呼叫 KeyDown／KeyUp，
/// 這裡把移動鍵記成「虛擬鍵」；HandleInput 原函式執行期間它查「前進／左右／跳躍有沒有按」時，替虛擬鍵回答「有」，
/// 指令與按鍵旗標由遊戲自己送、自己寫（和真的按鍵相同，本機的衝刺／轉向動畫也照常）。本機跳躍在 HandleInput 外讀，
/// 另外在虛擬跳躍鍵按下那一幀之後的遊戲更新裡，對 IsInputIdPressed(跳躍) 回答「有」（AnswerJump）。
/// 不變式：不寫遊戲記憶體、不自己送指令；除了 AnswerJump，輸入查詢只在 HandleInput 原函式期間、同一執行緒才改答案，其餘照原函式；
/// 玩家自己按的鍵照原函式回答（兩者取「或」）；director 指標只在該次呼叫內使用。只在主執行緒使用。
/// </summary>
internal static unsafe class RaceDirectDrive {
	// HandleInput 呼叫點（Dalamud 對 E8 開頭的特徵碼回傳呼叫目標）。
	internal const string HandleInputCallSig = "E8 ?? ?? ?? ?? 48 8B CF E8 ?? ?? ?? ?? 48 8B CF E8 ?? ?? ?? ?? 48 8D 9F ?? ?? ?? ??";
	// HandleInput 查的輸入編號（台服 7.30 反組譯：前進→加速、左轉／左平移→左、右轉／右平移→右、跳躍）。
	internal const int InputForward = 0x141, InputLeft = 0x143, InputStrafeLeft = 0x145, InputRight = 0x144, InputStrafeRight = 0x146, InputJump = 0x15C;
	private const long StaleMs = 500, GapMs = 1000;

	internal enum InitState { NotTried, Ready, NotFound, LayoutMismatch, HookFailed }

	private delegate void HandleInputDelegate(nint director);
	private delegate byte InputQueryDelegate(nint input, int inputId);

	private static Hook<HandleInputDelegate>? _hook;
	// 兩個輸入查詢 hook 平時停用（全遊戲每幀呼叫很多次），只在開車時打開（Tick）。
	private static Hook<InputQueryDelegate>? _downHook, _pressedHook;
	// 遊戲的 IsInputIdPressed：本機跳躍不在 HandleInput 裡讀（那裡只送指令），要在整個遊戲更新期間回答。
	// 拿不到＝跳躍改用送鍵（JumpDirect 為 false），加速／轉向照舊。
	private static Hook<InputQueryDelegate>? _jumpHook;
	internal static string JumpDetail = "";
	private static int _flagBase;
	internal static InitState State = InitState.NotTried;
	internal static string StateDetail = "";
	internal static bool InputHooksOn;

	// 虛擬鍵：0 加速、1 左轉、2 右轉、3 跳躍。
	private static readonly bool[] _want = new bool[4];
	private static bool _tracking, _prevJump, _answering;
	private static int _answerThread;
	private static long _fedAt, _lastCall;
	private static bool _modeOk;
	// 本場統計（賽後一行）：想加速的幀數、其中遊戲加速旗標為開的幀數、跳躍次數。
	private static int _wantAccelFrames, _accelFlagFrames, _jumps;
	private static bool _flagAccel, _flagBrake;
	private static long _flagAt;
	// 框架幀序號（Tick 遞增）；_jumpFrame＝虛擬跳躍鍵按下的那一幀，只在那一幀之後的遊戲更新裡回答「剛按下」。
	private static long _frame, _jumpFrame = -1;
	private static int _mainThread;

	// 掛上了但比賽中遊戲一直沒呼叫 HandleInput＝這場改回送鍵（Plugin 判定、每場重設）。
	internal static bool Stalled;
	// 直送跳躍量不到離地＝這場跳躍改用送鍵（Plugin 判定、每場重設）。
	internal static bool JumpBroken;

	internal static bool Active => State == InitState.Ready && Plugin.Configuration.DirectMovement && !Stalled;

	/// <summary>跳躍也走虛擬鍵；false＝跳躍照舊送鍵（要前景）。</summary>
	internal static bool JumpDirect => Active && _jumpHook != null && !JumpBroken;

	internal static bool JumpHooked => _jumpHook != null;

	internal static bool CalledWithin(long ms) => Environment.TickCount64 - _lastCall <= ms;

	internal static bool CalledSince(long tickMs) => _lastCall >= tickMs;

	/// <summary>
	/// 遊戲自己的加速／減速旗標（最近一次 HandleInput 之後讀到的；含玩家自己按的鍵）。
	/// 給配速取樣用：耗量要依遊戲實際在不在加速分類，不是插件想不想加速。超過 300 毫秒沒更新＝回 false。
	/// </summary>
	internal static bool TryGetInputFlags(out bool accelerating, out bool braking) {
		accelerating = _flagAccel;
		braking = _flagBrake;
		return State == InitState.Ready && Environment.TickCount64 - _flagAt <= 300;
	}

	/// <summary>只試一次。找不到／對不上＝停用並記原因，插件照常（移動照舊送鍵）。</summary>
	internal static void Init(ISigScanner scanner, IGameInteropProvider interop) {
		if (State != InitState.NotTried) return;
		// 從建構子呼叫：受管理例外不可讓插件載入失敗（掛上之後沒有會擲的步驟）。
		try {
			InitCore(scanner, interop);
		} catch (Exception e) {
			if (State == InitState.NotTried) Fail(InitState.LayoutMismatch, $"初始化失敗：{e.Message}");
		}
	}

	private static void InitCore(ISigScanner scanner, IGameInteropProvider interop) {
		if (!scanner.TryScanText(HandleInputCallSig, out var fn) || fn == 0) {
			Fail(InitState.NotFound, "找不到遊戲的賽鳥輸入處理函式");
			return;
		}
		// Dalamud 的掃描器搜的是模組副本：TextSectionBase 指在副本裡，TryScanText 回的卻是實際位址。
		// 範圍檢查用實際模組基址；解析讀副本（磁碟上的原始位元組，別的插件掛了 hook 也不影響）。
		var textBase = scanner.Module.BaseAddress + (nint)scanner.TextSectionOffset;
		var textEnd = textBase + scanner.TextSectionSize;
		if (fn < textBase || fn >= textEnd) {
			Fail(InitState.NotFound, "賽鳥輸入處理函式不在程式碼區段");
			return;
		}
		var len = (int)Math.Min(0x400, textEnd - fn);
		var readAt = scanner.IsCopy ? scanner.TextSectionBase + (fn - textBase) : fn;
		var layout = HandleInputLayout.Parse(new ReadOnlySpan<byte>((void*)readAt, len), fn);
		if (layout.Error != null) {
			Fail(InitState.LayoutMismatch, layout.Error);
			return;
		}
		// 不可寫 &((Character*)0)->Mode：JIT 對空指標取欄位位址會插入空值檢查＝擲 NullReferenceException。
		if (layout.ModeOffset != ModeFieldOffset()) {
			Fail(InitState.LayoutMismatch, $"角色模式位移 0x{layout.ModeOffset:X} 與 ClientStructs 不同");
			return;
		}
		foreach (var f in (ReadOnlySpan<nint>)[layout.SendEventCommand, layout.InputDown, layout.InputPressed]) {
			if (f >= textBase && f < textEnd) continue;
			Fail(InitState.LayoutMismatch, "送指令或輸入查詢函式不在程式碼區段");
			return;
		}
		try {
			_downHook = interop.HookFromAddress<InputQueryDelegate>(layout.InputDown, DownDetour);
			_pressedHook = interop.HookFromAddress<InputQueryDelegate>(layout.InputPressed, PressedDetour);
			_hook = interop.HookFromAddress<HandleInputDelegate>(fn, Detour);
			_hook.Enable();
		} catch (Exception e) {
			DisposeHooks();
			Fail(InitState.HookFailed, $"掛載失敗：{e.Message}");
			return;
		}
		_flagBase = layout.FlagBase;
		State = InitState.Ready;
		Plugin.Log.Information($"[DirectDrive] 加速／轉向直送已就緒（旗標位移 0x{_flagBase:X}、輸入查詢 0x{layout.InputDown:X}／0x{layout.InputPressed:X}）");
		InitJump(scanner, interop, layout, fn, textBase, textEnd);
	}

	// 跳躍掛不上不影響加速／轉向：只記原因，跳躍照舊送鍵。
	private static void InitJump(ISigScanner scanner, IGameInteropProvider interop, HandleInputLayout layout, nint fn, nint textBase, nint textEnd) {
		var q = (nint)InputData.Addresses.IsInputIdPressed.Value;
		string? why = null;
		if (q < textBase || q >= textEnd) why = "找不到遊戲的「剛按下」輸入查詢";
		else if (q == layout.InputPressed || q == layout.InputDown || q == fn) why = "「剛按下」輸入查詢與賽鳥輸入處理重複";
		else if (!ReadsPressedMask(scanner, q, textBase, textEnd) || !ReadsPressedMask(scanner, layout.InputPressed, textBase, textEnd))
			why = "「剛按下」輸入查詢讀的不是同一份按鍵狀態";
		if (why == null) {
			try {
				_jumpHook = interop.HookFromAddress<InputQueryDelegate>(q, JumpDetour);
			} catch (Exception e) {
				_jumpHook?.Dispose();
				_jumpHook = null;
				why = $"掛載失敗：{e.Message}";
			}
		}
		if (why != null) {
			JumpDetail = why;
			Plugin.Log.Information($"[DirectDrive] 跳躍直送停用，跳躍改用送鍵：{why}");
			return;
		}
		Plugin.Log.Information($"[DirectDrive] 跳躍直送已就緒（輸入查詢 0x{q:X}）");
	}

	// 兩個「剛按下」查詢都讀 InputData+0x4B0（這一幀剛按下的鍵）：mov eax, [rbx+0x4B0]。讀副本（見 InitCore）。
	private static bool ReadsPressedMask(ISigScanner scanner, nint f, nint textBase, nint textEnd) {
		var at = scanner.IsCopy ? scanner.TextSectionBase + (f - textBase) : f;
		return new ReadOnlySpan<byte>((void*)at, (int)Math.Min(0x100, textEnd - f)).IndexOf((ReadOnlySpan<byte>)[0x8B, 0x83, 0xB0, 0x04, 0x00, 0x00]) >= 0;
	}

	private static int ModeFieldOffset() =>
		typeof(Character).GetField(nameof(Character.Mode))?.GetCustomAttribute<FieldOffsetAttribute>()?.Value ?? -1;

	private static void Fail(InitState state, string why) {
		State = state;
		StateDetail = why;
		Plugin.Log.Information($"[DirectDrive] 加速／轉向直送停用，改用送鍵：{why}");
	}

	private static void DisposeHooks() {
		_hook?.Dispose();
		_hook = null;
		_jumpHook?.Dispose();
		_jumpHook = null;
		_downHook?.Dispose();
		_downHook = null;
		_pressedHook?.Dispose();
		_pressedHook = null;
		InputHooksOn = false;
	}

	// 卸載後遊戲查不到虛擬鍵，下一次 HandleInput 自己送「放開」，不會卡在加速。
	internal static void Dispose() => DisposeHooks();

	/// <summary>決策層每幀走到移動段時呼叫：餵食時間與這一幀角色是否在賽鳥模式。</summary>
	internal static void Feed(bool modeOk) {
		_fedAt = Environment.TickCount64;
		_modeOk = modeOk;
	}

	/// <summary>每幀在框架更新開頭呼叫：開車中才打開輸入查詢 hook。不在 HandleInput 期間切換。</summary>
	internal static void Tick() {
		_frame++;
		_mainThread = Environment.CurrentManagedThreadId;
		if (_downHook == null || _pressedHook == null) return;
		var on = Driving();
		if (on == InputHooksOn) return;
		try {
			if (on) {
				_downHook.Enable();
				_pressedHook.Enable();
				_jumpHook?.Enable();
			} else {
				_downHook.Disable();
				_pressedHook.Disable();
				_jumpHook?.Disable();
			}
			InputHooksOn = on;
		} catch (Exception e) {
			Fault(e);
		}
	}

	private static int Channel(int code) {
		var c = Plugin.Configuration;
		if (code == c.KC_W) return 0;
		if (code == c.KC_A) return 1;
		if (code == c.KC_D) return 2;
		if (code == c.KC_SPACE) return 3;
		return -1;
	}

	/// <summary>回 true＝這個鍵改記成虛擬鍵、呼叫端不送鍵。</summary>
	internal static bool TryKeyDown(int code) {
		if (!Active) return false;
		var ch = Channel(code);
		if (ch < 0) return false;
		if (ch == 3) {
			if (!JumpDirect) return false;
			if (!_want[3]) _jumpFrame = _frame;
		}
		_want[ch] = true;
		return true;
	}

	/// <summary>回 true＝只放開虛擬鍵。這個鍵若是開模式前用送鍵按下的（仍在 HeldKeys），交回送鍵路徑放開。</summary>
	internal static bool TryKeyUp(int code) {
		var ch = Channel(code);
		if (ch >= 0) _want[ch] = false;
		return ch >= 0 && Active && !HeldKeys.IsDown(code);
	}

	internal static void ClearKeys() => Array.Clear(_want);

	internal static bool IsMoveKey(int code) => Channel(code) >= 0;

	private static bool Driving() =>
		Active && Plugin.Configuration.Enabled && Plugin.SessionActive && Plugin.isRunning && !Plugin.StopLatched
		&& _modeOk && Environment.TickCount64 - _fedAt <= StaleMs;

	private static void Detour(nint director) {
		try {
			BeginInput();
		} catch (Exception e) {
			Fault(e);
		}
		try {
			_hook!.Original(director);
		} finally {
			_answering = false;
		}
		try {
			EndInput(director);
		} catch (Exception e) {
			Fault(e);
		}
	}

	// 受管理例外不可穿出原生框架：停用直送、交回送鍵（輸入查詢 hook 由 Tick 關掉）。
	private static void Fault(Exception e) {
		_answering = false;
		_tracking = false;
		State = InitState.HookFailed;
		StateDetail = $"執行時錯誤：{e.Message}";
		Plugin.Log.Error(e, "[DirectDrive] 直送失敗，改用送鍵");
	}

	private static byte DownDetour(nint input, int inputId) =>
		_answering && Answer(false, inputId) ? (byte)1 : _downHook!.Original(input, inputId);

	private static byte PressedDetour(nint input, int inputId) =>
		_answering && Answer(true, inputId) ? (byte)1 : _pressedHook!.Original(input, inputId);

	private static byte JumpDetour(nint input, int inputId) =>
		AnswerJump(inputId) ? (byte)1 : _jumpHook!.Original(input, inputId);

	/// <summary>
	/// 遊戲的 IsInputIdPressed 的答案：只對跳躍、只在虛擬跳躍鍵按下那一幀之後的那一次遊戲更新、只在主執行緒回答「有」
	///（和真的按一下空白鍵的「剛按下」一樣只有一幀）；其餘照原函式。
	/// </summary>
	internal static bool AnswerJump(int inputId) =>
		inputId == InputJump && _jumpFrame == _frame && InputHooksOn && Environment.CurrentManagedThreadId == _mainThread;

	/// <summary>
	/// 輸入查詢的答案：回 true＝替虛擬鍵回答「有按」；false＝照原函式（玩家自己的鍵）。
	/// <paramref name="pressed"/>＝「這一幀剛按下」的查詢（跳躍只在虛擬鍵按下的那一次回答）。
	/// </summary>
	internal static bool Answer(bool pressed, int inputId) {
		if (!_answering || Environment.CurrentManagedThreadId != _answerThread) return false;
		if (pressed) return inputId == InputJump && _want[3] && !_prevJump;
		return inputId switch {
			InputForward => _want[0],
			InputLeft or InputStrafeLeft => _want[1],
			InputRight or InputStrafeRight => _want[2],
			_ => false,
		};
	}

	/// <summary>HandleInput 原函式之前：決定這一次要不要替虛擬鍵回答；開始／交還時記一行。</summary>
	internal static void BeginInput() {
		var now = Environment.TickCount64;
		// 隔太久沒被呼叫＝換了一場（director 換了），上一場的追蹤作廢。
		if (now - _lastCall > GapMs) _tracking = false;
		_lastCall = now;
		var driving = Driving() && InputHooksOn;
		if (driving && !_tracking) {
			_tracking = true;
			_prevJump = false;
			Plugin.Log.Information("[DirectDrive] 開始直送加速／轉向（不需遊戲在前景）");
		} else if (!driving && _tracking) {
			_tracking = false;
			Plugin.Log.Information("[DirectDrive] 交還加速／轉向");
		}
		_answerThread = Environment.CurrentManagedThreadId;
		_answering = driving;
	}

	/// <summary>HandleInput 原函式之後：更新跳躍邊緣與本場統計（旗標只讀）。</summary>
	internal static void EndInput(nint director) {
		// 旗標只讀；直送不在開車中（送鍵路徑）時也記，配速取樣要用。位移 b＝加速、b+3＝減速（版面解析已驗連號）。
		if (_flagBase != 0) {
			_flagAccel = ((byte*)director)[_flagBase] != 0;
			_flagBrake = ((byte*)director)[_flagBase + 3] != 0;
			_flagAt = Environment.TickCount64;
		}
		if (!_tracking) return;
		if (_want[3] && !_prevJump) _jumps++;
		_prevJump = _want[3];
		if (!_want[0]) return;
		_wantAccelFrames++;
		if (_flagBase != 0 && ((byte*)director)[_flagBase] != 0) _accelFlagFrames++;
	}

	/// <summary>賽後一行（離開賽道時呼叫）：本場直送的統計，沒有直送過就不記。</summary>
	internal static void LogRaceSummary() {
		if (_wantAccelFrames == 0 && _jumps == 0) return;
		var pct = _wantAccelFrames > 0 ? $"{100 * _accelFlagFrames / _wantAccelFrames}%" : "?";
		Plugin.Log.Information($"[DirectDrive] 本場直送：想加速 {_wantAccelFrames} 幀、其中遊戲加速狀態為開 {_accelFlagFrames} 幀（{pct}）、跳躍 {_jumps} 次");
		_wantAccelFrames = _accelFlagFrames = _jumps = 0;
	}
}

/// <summary>
/// 從 HandleInput 本體認出台服版面：角色模式位移、四組 on/off 指令共用的送指令函式、按鍵旗標位移、
/// 兩個輸入查詢函式（按住／剛按下）。任何一條對不上＝回 Error（呼叫端停用直送）。
/// 改版日檢查腳本 sigscan/latihaschocobo_direct_check.py 用同一套規則。
/// </summary>
internal readonly record struct HandleInputLayout(int ModeOffset, nint SendEventCommand, int FlagBase, nint InputDown, nint InputPressed, string? Error) {
	private static readonly byte[] SendPrefix = [0x45, 0x33, 0xC9, 0x45, 0x33, 0xC0, 0x48, 0x8B, 0xCB, 0x41, 0x8D, 0x51];
	private static readonly byte[] MovRbxRcx = [0x48, 0x8B, 0xD9];
	private static readonly byte[] Commands = [0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x16, 0x17, 0x10];
	// mov edx, 輸入編號; mov rcx, rdi; call 查詢函式。按住類（加速、左、右、減速）與剛按下類（跳躍）各共用一個函式。
	private static readonly int[] DownIds = [0x141, 0x222, 0x143, 0x145, 0x144, 0x146, 0x142];
	private static readonly int[] PressedIds = [0x15C, 0x20B];

	private static HandleInputLayout Bad(string why) => new(0, 0, 0, 0, 0, why);

	internal static HandleInputLayout Parse(ReadOnlySpan<byte> code, nint va) {
		if (code.Slice(0, Math.Min(0x20, code.Length)).IndexOf(MovRbxRcx) < 0) return Bad("函式開頭沒有 mov rbx, rcx");
		var modeAt = FindCmpMode(code);
		if (modeAt < 0) return Bad("找不到角色模式＝賽鳥的比較");
		var modeOffset = BitConverter.ToInt32(code.Slice(modeAt + 2, 4));
		Span<int> flagOf = stackalloc int[Commands.Length];
		Span<int> seen = stackalloc int[Commands.Length];
		nint target = 0;
		for (var i = 0; i + SendPrefix.Length + 6 <= code.Length; i++) {
			if (!code.Slice(i, SendPrefix.Length).SequenceEqual(SendPrefix)) continue;
			var imm = code[i + SendPrefix.Length];
			var k = Array.IndexOf(Commands, imm);
			var call = i + SendPrefix.Length + 1;
			// 掃描窗可能越過函式結尾：不認得的指令值或後面不是 call 就略過，靠下面的「指令組不齊」把關。
			if (k < 0 || code[call] != 0xE8) continue;
			if (++seen[k] > 1) return Bad($"指令 0x{imm:X2} 出現不只一次");
			var t = va + call + 5 + BitConverter.ToInt32(code.Slice(call + 1, 4));
			if (target != 0 && t != target) return Bad("各指令呼叫的送指令函式不同");
			target = t;
			flagOf[k] = imm == 0x10 ? 0 : FlagStore(code, call + 5);
			if (imm != 0x10 && flagOf[k] <= 0) return Bad($"指令 0x{imm:X2} 之後沒有寫按鍵旗標");
		}
		foreach (var s in seen)
			if (s != 1) return Bad("指令組不齊");
		var b = flagOf[0];
		for (var k = 0; k < 8; k++)
			if (flagOf[k] != b + k / 2) return Bad("按鍵旗標位移不連號");
		var down = QueryTarget(code, va, DownIds, out var err);
		if (err != null) return Bad(err);
		var pressed = QueryTarget(code, va, PressedIds, out err);
		if (err != null) return Bad(err);
		if (down == pressed) return Bad("按住與剛按下的輸入查詢是同一個函式");
		return new HandleInputLayout(modeOffset, target, b, down, pressed, null);
	}

	// 每個編號恰好一次 mov edx,imm32; mov rcx,rdi; call，且全部呼叫同一個函式；回那個函式。
	private static nint QueryTarget(ReadOnlySpan<byte> code, nint va, int[] ids, out string? error) {
		nint target = 0;
		foreach (var id in ids) {
			var hits = 0;
			for (var i = 0; i + 13 <= code.Length; i++) {
				if (code[i] != 0xBA || BitConverter.ToInt32(code.Slice(i + 1, 4)) != id) continue;
				if (code[i + 5] != 0x48 || code[i + 6] != 0x8B || code[i + 7] != 0xCF || code[i + 8] != 0xE8) continue;
				var t = va + i + 13 + BitConverter.ToInt32(code.Slice(i + 9, 4));
				if (target != 0 && t != target) {
					error = $"輸入 0x{id:X} 呼叫的查詢函式不同";
					return 0;
				}
				target = t;
				hits++;
			}
			if (hits == 1) continue;
			error = $"輸入 0x{id:X} 的查詢出現 {hits} 次（要 1）";
			return 0;
		}
		error = null;
		return target;
	}

	// cmp byte ptr [rax+disp32], 0x0C
	private static int FindCmpMode(ReadOnlySpan<byte> code) {
		for (var i = 0; i + 7 <= Math.Min(code.Length, 0x40); i++)
			if (code[i] == 0x80 && code[i + 1] == 0xB8 && code[i + 6] == 0x0C) return i;
		return -1;
	}

	// mov byte ptr [rbx+disp32], r8（可帶 REX）；回 disp32，不是就回 -1。
	private static int FlagStore(ReadOnlySpan<byte> code, int at) {
		if (at < code.Length && code[at] is >= 0x40 and <= 0x4F) at++;
		if (at + 6 > code.Length || code[at] != 0x88 || (code[at + 1] & 0xC7) != 0x83) return -1;
		return BitConverter.ToInt32(code.Slice(at + 2, 4));
	}
}
