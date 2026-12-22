// 部分做法（hook 賽鳥 director 的 HandleInput、以 SendEventCommand 送加速／轉向／跳躍指令與其指令值）
// 取自 Saucy（Puni.sh，BSD 3-Clause），HandleInput 呼叫點特徵碼取自 FFXIVClientStructs（MIT）；
// 來源版本與授權全文見 THIRD-PARTY-NOTICES.md。
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Game;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace LatihasChocobo;

/// <summary>
/// 加速／轉向／跳躍改由遊戲自己的 HandleInput 送指令（不送鍵、不需前景）。決策層照舊呼叫 KeyDown／KeyUp，
/// 這裡把移動鍵記成「虛擬鍵」，HandleInput 每幀依虛擬鍵送出與按鍵等價的指令。
/// 不變式：detour 一律先呼叫原函式；不寫遊戲記憶體（director 的按鍵旗標只讀）；director 指標只在該次呼叫內使用。
/// 玩家實際按著的方向（旗標為 1）由原函式負責、這裡不碰；交還時把伺服器狀態補回旗標值。只在主執行緒使用。
/// </summary>
internal static unsafe class RaceDirectDrive {
	// HandleInput 呼叫點（Dalamud 對 E8 開頭的特徵碼回傳呼叫目標）。
	internal const string HandleInputCallSig = "E8 ?? ?? ?? ?? 48 8B CF E8 ?? ?? ?? ?? 48 8B CF E8 ?? ?? ?? ?? 48 8D 9F ?? ?? ?? ??";
	internal const int AccelerateOn = 10, TurnLeftOn = 12, TurnRightOn = 14, JumpCommand = 16;
	private const long StaleMs = 500, GapMs = 1000;

	internal enum InitState { NotTried, Ready, NotFound, LayoutMismatch, HookFailed }

	private delegate void HandleInputDelegate(nint director);

	private static Hook<HandleInputDelegate>? _hook;
	private static nint _sendEventCommand;
	private static int _flagBase;
	internal static InitState State = InitState.NotTried;
	internal static string StateDetail = "";

	// 虛擬鍵：0 加速、1 左轉、2 右轉、3 跳躍。
	private static readonly bool[] _want = new bool[4];
	// 交給伺服器的狀態（只在 _tracking 時有意義）；0～2 同上。
	private static readonly bool[] _server = new bool[3];
	private static bool _tracking, _prevJump;
	private static long _fedAt, _lastCall;
	private static bool _modeOk;
	private static int _sentThisRace;

	// 掛上了但比賽中遊戲一直沒呼叫 HandleInput＝這場改回送鍵（Plugin 判定、每場重設）。
	internal static bool Stalled;

	internal static bool Active => State == InitState.Ready && Plugin.Configuration.DirectMovement && !Stalled;

	internal static bool CalledWithin(long ms) => Environment.TickCount64 - _lastCall <= ms;

	internal static bool CalledSince(long tickMs) => _lastCall >= tickMs;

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
		if (layout.SendEventCommand < textBase || layout.SendEventCommand >= textEnd) {
			Fail(InitState.LayoutMismatch, "送指令函式不在程式碼區段");
			return;
		}
		try {
			_hook = interop.HookFromAddress<HandleInputDelegate>(fn, Detour);
			_hook.Enable();
		} catch (Exception e) {
			_hook?.Dispose();
			_hook = null;
			Fail(InitState.HookFailed, $"掛載失敗：{e.Message}");
			return;
		}
		_sendEventCommand = layout.SendEventCommand;
		_flagBase = layout.FlagBase;
		State = InitState.Ready;
		Plugin.Log.Information($"[DirectDrive] 加速／轉向直送已就緒（旗標位移 0x{_flagBase:X}）");
	}

	private static int ModeFieldOffset() =>
		typeof(Character).GetField(nameof(Character.Mode))?.GetCustomAttribute<FieldOffsetAttribute>()?.Value ?? -1;

	private static void Fail(InitState state, string why) {
		State = state;
		StateDetail = why;
		Plugin.Log.Information($"[DirectDrive] 加速／轉向直送停用，改用送鍵：{why}");
	}

	internal static void Dispose() {
		var stuck = _tracking && (_server[0] || _server[1] || _server[2]);
		_hook?.Dispose();
		_hook = null;
		if (stuck) Plugin.Log.Information("[DirectDrive] 卸載時賽鳥可能仍在加速或轉向；按一下加速鍵或方向鍵即可恢復");
	}

	/// <summary>決策層每幀走到移動段時呼叫：餵食時間與這一幀角色是否在賽鳥模式。</summary>
	internal static void Feed(bool modeOk) {
		_fedAt = Environment.TickCount64;
		_modeOk = modeOk;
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
		var pre = ReadFlags(director);
		_hook!.Original(director);
		try {
			AfterOriginal(director, pre);
		} catch (Exception e) {
			// 受管理例外不可穿出原生框架：停用直送、交回送鍵。
			State = InitState.HookFailed;
			StateDetail = $"執行時錯誤：{e.Message}";
			_tracking = false;
			Plugin.Log.Error(e, "[DirectDrive] 直送失敗，改用送鍵");
		}
	}

	private static int ReadFlags(nint director) {
		if (_flagBase == 0) return 0;
		var p = (byte*)director + _flagBase;
		return (p[0] != 0 ? 1 : 0) | (p[1] != 0 ? 2 : 0) | (p[2] != 0 ? 4 : 0);
	}

	/// <summary>原函式跑完之後：開車中把伺服器狀態對齊虛擬鍵；不開車而還在追蹤＝把伺服器狀態補回旗標值後結束追蹤。</summary>
	internal static void AfterOriginal(nint director, int pre) {
		var post = ReadFlags(director);
		var now = Environment.TickCount64;
		// 隔太久沒被呼叫＝換了一場（director 換了），上一場的追蹤作廢、不補送。
		if (now - _lastCall > GapMs) _tracking = false;
		_lastCall = now;
		var driving = Driving();
		if (!driving && !_tracking) return;
		if (!_tracking) {
			for (var ch = 0; ch < 3; ch++) _server[ch] = (post >> ch & 1) != 0;
			_prevJump = false;
			_sentThisRace = 0;
			_tracking = true;
			Plugin.Log.Information("[DirectDrive] 開始直送加速／轉向（不需遊戲在前景）");
		}
		for (var ch = 0; ch < 3; ch++) {
			var flag = (post >> ch & 1) != 0;
			// 旗標只在原函式送指令時改變，且改成剛送出的狀態。
			if (((pre ^ post) >> ch & 1) != 0) _server[ch] = flag;
			if (driving && flag) continue;
			var target = driving ? _want[ch] : flag;
			if (_server[ch] == target) continue;
			Send(director, AccelerateOn + ch * 2 + (target ? 0 : 1));
			_server[ch] = target;
		}
		if (!driving) {
			_tracking = false;
			Plugin.Log.Information($"[DirectDrive] 交還加速／轉向（本次直送 {_sentThisRace} 個指令）");
			return;
		}
		if (_want[3] && !_prevJump) Send(director, JumpCommand);
		_prevJump = _want[3];
	}

	private static void Send(nint director, int command) {
		_sentThisRace++;
		((delegate* unmanaged<nint, int, int, int, void>)_sendEventCommand)(director, command, 0, 0);
	}
}

/// <summary>
/// 從 HandleInput 本體認出台服版面：角色模式位移、四組 on/off 指令共用的送指令函式、按鍵旗標位移。
/// 任何一條對不上＝回 Error（呼叫端停用直送）。改版日檢查腳本 sigscan/latihaschocobo_direct_check.py 用同一套規則。
/// </summary>
internal readonly record struct HandleInputLayout(int ModeOffset, nint SendEventCommand, int FlagBase, string? Error) {
	private static readonly byte[] SendPrefix = [0x45, 0x33, 0xC9, 0x45, 0x33, 0xC0, 0x48, 0x8B, 0xCB, 0x41, 0x8D, 0x51];
	private static readonly byte[] MovRbxRcx = [0x48, 0x8B, 0xD9];
	private static readonly byte[] Commands = [0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x16, 0x17, 0x10];

	private static HandleInputLayout Bad(string why) => new(0, 0, 0, why);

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
		return new HandleInputLayout(modeOffset, target, b, null);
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
