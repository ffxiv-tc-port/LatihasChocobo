﻿using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using System.Threading;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using System.Runtime.InteropServices;
using Dalamud.Game;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using static LatihasChocobo.Constant;
using HotbarSlotType = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlotType;
using AtkValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;
using CSCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using CharacterModes = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes;

namespace LatihasChocobo;

[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Local")]
[SuppressMessage("ReSharper", "AutoPropertyCanBeMadeGetOnly.Local")]
[SuppressMessage("ReSharper", "ClassNeverInstantiated.Global")]
public sealed class Plugin : IDalamudPlugin {
	public enum Direction {
		Left,
		Right,
		Front,
		FrontUp,
		InValid
	}

	private static IntPtr mwh;
	// 建構子在載入執行緒寫一次，其餘讀寫都在主執行緒。
	internal static volatile bool isRunning;
	// 艦隊急停：Action<string>，參數是呼叫端署名；與 BOCCHI.StopAll／HoardFarm.StopAll 同形。名字與型別是對外契約。
	private const string StopAllIpcName = "LatihasChocobo.StopAll";
	private readonly ICallGateProvider<string, object> _stopAllProvider;
	// 由 IPC（任何執行緒）寫入、主執行緒下一幀取走；null＝沒有待處理的急停。
	private static string? _pendingExternalStop;
	// 急停後為真：不再自動開跑、不再自動匹配，直到使用者重新開始（見 ClearStopLatch 的呼叫點）。不寫進設定檔，重新載入插件即清除。
	internal static volatile bool StopLatched;
	internal static volatile string StopLatchSource = "";
	// 「本次執行」：不存檔，只有主介面的「開始」「立刻匹配」會設真 ⇒ 載入、重載、進賽道、登入、換區都不會自己開始。
	// 「啟用」「自動循環」只表示允許；開跑、循環報名、補按參加都要這個旗標。只在主執行緒寫。
	internal static volatile bool SessionActive;
	// 舊設定存成「啟用」的使用者，登入後在聊天欄提示一次改成要按「開始」。
	private static bool _manualStartNoticePending;
	internal static int LastRaceExpGain;
	private static short _expOnRaceEnter;
	// 賽後一行（比較改動前後成績用）：進賽道時的 MGP（-1＝讀不到或還沒進）、結果視窗第一次出現時抄的 AtkValues。
	private static long _mgpOnRaceEnter = -1;
	private static readonly RouteFollower _route = new();
	// 內建路線只解析一次；null＝還沒試，空陣列＝試過但讀不到。
	private static RouteTrack[]? _routeTracks;
	// 路線轉向的時間基準（開賽時刻）：float 秒數從這裡起算才夠精確。
	private static long _routeEpochMs;
	private static string? _resultDump, _resultTime;
	private static int _resultRank = -1;
	// 結果視窗 [0]＋[4]（兩行「競賽經驗值」）：遊戲的經驗讀不到時才拿來記戰績；-1＝沒讀到。
	private static int _resultExp = -1;
	// 比賽資訊面板（主執行緒寫、主執行緒的 Draw 讀）：這場結果視窗抄到的 8 列，離開賽道時才換成「上一場」。
	private static readonly ResultEntry[] _resultTableStage = new ResultEntry[RaceTactics.ResultRows];
	private static bool _resultTableStageValid;
	internal static readonly ResultEntry[] LastResultTable = new ResultEntry[RaceTactics.ResultRows];
	internal static bool LastResultTableValid, LastResultSeen;
	internal static ushort LastResultTerritory;
	internal static RaceRecord? LastResultRecord;
	// 每進一次賽道加一：面板用來知道換場了（重設對手追蹤）。
	internal static int RaceSerial;
	// 面板顯示的「外掛目前判斷」：TickTactics／TickPace 每幀寫；*At＝寫入時刻（Environment.TickCount64），太舊＝這一幀沒在判斷。
	internal static RaceSituation LastSituation;
	internal static TacticDecision LastItemDecision, LastPaceDecision;
	internal static readonly bool[] LastAbilityReady = new bool[2];
	internal static long LastSituationAt, LastPaceAt;
	private static short _expMaxOnRaceEnter;
	private static ushort _raceStartTerritory;
	private static readonly Random _random = new();
	internal static readonly Dictionary<uint, string> GoodObjectType = new() {
		[2005024] = "黃寶箱",
		[2005025] = "藍寶箱",
		[2005038] = "藍加速",
		[2005041] = "綠體力"
		// 3597（舊標「特殊NPC」）刻意不列：BNpcBase 與障礙怪 3595／3596 同陣營同形，不能確定是好東西。
	};
	internal static readonly Dictionary<uint, string> BadObjectType = new() {
		[2005039] = "紫減速",
		[2005040] = "紅眩暈",
		[3595] = "障礙怪物",
		[3596] = "移動障礙怪物"
	};
	private static readonly Dictionary<int, long> PressTime = new();
	internal static bool speedHigh, canUseItem, L, H;
	// -1＝本場還沒讀到（進賽道時重設，不沿用上一場的值）。
	internal static float HpPercent = -1;
	// 任務清單的「進度」是已跑的路程；舊配速 L／H 比的是剩餘（＝100−已跑）。
	internal static float RaceProgressPct = -1;
	internal static int RaceRemainingPct = 100;
	private static long _raceEnteredTicks;
	// 配速：上一幀是否按住加速（遲滯）；_paceState 只用來在切換時記一行（-1 未記、0 放開、1 加速、2 照舊做法）。
	private static bool _paceSprinting;
	private static int _paceState = -1;
	private static float _superSprintFromProgress = -1, _superSprintFromHp;
	private static long _superSprintFromMs;
	// 配速的體力消耗：本場實測；不夠就用上一場量到的（整個插件生命週期，不存檔）。
	private static DrainMeter _drain;
	private static int _paceFlagFrames, _paceFlagOn, _paceManual;
	private static float _lastCruiseDrain = RaceTactics.DefaultCruiseDrain, _lastSprintDrain = RaceTactics.DefaultSprintDrain;
	// 賽後一行的體力曲線：每 10% 第一次到達時的體力與秒數（秒數 -1＝沒到），每段的加速幀比例；
	// 平均速度分巡航／加速／體力 0 三桶。預先配置，每幀只寫值。
	private static readonly float[] _curveHp = new float[11], _speedSum = new float[3];
	private static readonly float[] _curveSec = [-1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1];
	private static readonly int[] _curveHold = new int[10], _curveFrames = new int[10], _speedN = new int[3];
	private static long _lastItemUse;
	private static long LastPress2;
	// 看時機使用（SmartItemSkill）：每幀從技能列重認的格位內容；-1／0＝這一幀認不出。
	internal static int SlotItem = -1, SlotAbility2, SlotAbility3;
	// 3 號格的原始圖示（診斷技能 3 認不出用）：-1＝讀不到材質、-2＝找不到按鍵 3 的格。
	private static int SlotIcon3Raw = -2;
	private static int _heldItemId;
	private static long _heldItemSince;
	private static readonly long[] _abilityLastPress = new long[2];
	private static readonly bool[] _abilityPressed = new bool[2];
	// 本場 GetActionStatus 有沒有回過「可用」；到 30% 都沒有＝不信它，改用自己記的「按過沒」。
	private static bool _actionStatusEverReady, _actionStatusDistrust;
	private static bool _slotLayoutLogged;
	// 直接觸發熱鍵列退回送鍵的提示：每次「開始」後最多一次。
	private static bool _hotbarNoticeShown, _directDriveNoticeShown;
	// 熱鍵列觸發的生效確認，索引 0 道具、1 技能 2、2 技能 3；每場重設。_hbPendingAt＝0 表示沒有待確認。
	private static readonly long[] _hbPendingAt = new long[3];
	private static readonly int[] _hbPendingId = new int[3];
	private static readonly int[] _hbFailures = new int[3];
	private static readonly bool[] _hbBroken = new bool[3];
	// 待確認期間身上出現過封印（道具封印／能力封印）＝這次沒生效不算失敗。
	private static readonly bool[] _hbSealSeen = new bool[3];
	private static bool _hbBrokenNoticeShown;
	private static RaceStatus _raceStatusSeen, _raceStatusPrev;
	private static bool _jumpRecording;
	// 這一跳是不是直送；本場起跳／離地次數（[0] 直送、[1] 送鍵，賽後一行）。
	private static bool _jumpDirect;
	internal static readonly int[] _raceJumps = new int[2], _raceJumpsLifted = new int[2];
	private static readonly JumpArc _jumpArc = new();
	private static readonly JumpGate _jumpGate = new();
	// 延後起跳中的物件（TrapKey；-1＝沒有）、開始延的時間、最近一次延的原因。
	private static long _jumpDeferKey = -1, _jumpDeferSince;
	private static JumpGate.Hold _jumpDeferHold;
	// 跳躍校正值只改記憶體，離開賽道或卸載時才存檔（賽中不在主執行緒同步寫檔）。
	private static bool _jumpCalibrationDirty;
	private static readonly SpeedMeter _speedMeter = new();
	internal static float CurrentSpeed;
	// 這場比賽已經確保過一次前景（或本來就在前景）；離開比賽時清掉。只在主執行緒讀寫。
	private static bool _raceForegroundClaimed;
	// 本場開跑（isRunning 且在賽道）的第一幀；0＝還沒開跑。給直送「遊戲有沒有在呼叫 HandleInput」的判定用。
	private static long _raceRunningSinceMs;
	private static bool _foregroundYieldLogged;
	// YesAlready.PauseBother：Func<string, int, bool>（功能類別名、毫秒）；回 false＝找不到該功能或它本來就沒啟用。
	private const string YesAlreadyPauseBotherIpc = "YesAlready.PauseBother";
	private const string YesAlreadyResultFeature = "RaceChocoboResult";
	private const int ResultClaimMs = 60_000;
	private const long ResultClaimRenewMs = 20_000;
	private static ICallGateSubscriber<string, int, bool>? _yesAlreadyPauseBother;
	// 到期時刻與 YesAlready 同一種時鐘（Environment.TickCount64，毫秒），系統時間被調動也不會兩邊對不上。
	private static long _lastResultClaimAttempt, _resultClaimUntil;
	// 「暫停先於結果窗」用 Press 呼叫序號比先後：同一次 Press 裡才開始的暫停不算數（窗已在前一幀 PostSetup）。
	private static long _pressSeq, _resultClaimFromSeq, _resultFirstSeenSeq;
	private enum ResultClaim { Failed, Paused, YesAlreadyAbsent }
	// true＝目前的認定只是「YesAlready 不在」，不是真的暫停；每次 Press 都重查它出現了沒。
	private static bool _resultClaimByAbsence;
	private static object? _yesAlreadyListSnapshot;
	private static IExposedPlugin[] _yesAlreadyEntries = [];
	private static bool _resultClaimFailLogged;
	private readonly MainWindow _mainWindow;
	// ReSharper disable once MemberCanBePrivate.Global
	public readonly WindowSystem WindowSystem = new("LatihasChocobo");

	public Plugin() {
		Configuration = PluginInterface.GetPluginConfig() as MConfiguration ?? new MConfiguration();
		Configuration.Normalize();
		// 先讀賽道資料再掛任何介面：之後的讀寫都以「存檔路徑已經有了」為前提。
		TrackMemory.Init(PluginInterface.GetPluginConfigDirectory());
		if (Configuration.RecordsResetGen < MConfiguration.CurrentRecordsResetGen) ResetRecords("更新後第一次載入，清掉舊版的學習值與紀錄");
		_mainWindow = new MainWindow();
		WindowSystem.AddWindow(_mainWindow);
		var p = new CommandInfo(OnCommand) {
			HelpMessage = "打開主介面"
		};
		CommandManager.AddHandler("/lc", p);
		CommandManager.AddHandler("/latihaschocobo", p);
		PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
		PluginInterface.UiBuilder.OpenMainUi += OnCommand;
		TryFindGameWindow(out mwh);
		// 守衛的時鐘與解除掃描要排在 Press 前面: 同一個外掛內部的 Framework.Update 是單一 try/catch 包住
		// 整條多播委派, 排前面的處理常式擲例外會讓後面全部那個 tick 不被呼叫 —— 時鐘停掉等於逃生口永不到期。
		AddonPressGuard.Attach(Framework, AddonLifecycle);
		Framework.Update += Press;
		ClientState.TerritoryChanged += TerritoryChanged;
		ClientState.Logout += OnLogout;
		if (!Configuration.ManualStartNoticeShown) {
			if (Configuration.Enabled) _manualStartNoticePending = true;
			else Configuration.ManualStartNoticeShown = true;
		}
		// 重載時人在賽道上只接著記賽道資料，不自動開跑（要按「開始」）。
		if (InRace()) { _raceStartTerritory = ClientState.TerritoryType; RaceSerial++; TrackMemory.StartRace(); StartRoute(_raceStartTerritory); }
		EnsureDirectDrive();
		_stopAllProvider = PluginInterface.GetIpcProvider<string, object>(StopAllIpcName);
		_stopAllProvider.RegisterAction(RequestStopAll);
	}

	// IPC 端點，任何執行緒：先設急停閘（排著的延遲動作到期時看得到），主執行緒上當場停，其他執行緒下一幀在 Press 停。不擲例外給呼叫端。
	private static void RequestStopAll(string? source) {
		var label = string.IsNullOrWhiteSpace(source) ? "?" : source.Trim();
		StopLatchSource = label;
		StopLatched = true;
		try {
			if (Framework.IsInFrameworkUpdateThread) {
				StopAll(label);
				return;
			}
		} catch (Exception e) {
			Log.Error(e, $"[StopAll] 急停（{label}）執行失敗");
			return;
		}
		Interlocked.Exchange(ref _pendingExternalStop, label);
	}

	// 與取消「啟用」同一個停止點（isRunning＝false、放開按著的鍵），另外作廢排著的延遲開跑／匹配並設急停閘。設定不動。只在主執行緒呼叫。
	private static void StopAll(string reason) {
		StopLatchSource = reason;
		StopLatched = true;
		DelayTicket.Advance();
		var wasRunning = isRunning;
		isRunning = false;
		var held = HeldKeys.Count;
		ReleaseHeldKeys();
		Log.Info($"[StopAll] 收到急停（{reason}）：{(wasRunning ? "賽中自動操作已停止" : "原本沒有在賽中操作")}，放開 {held} 個按著的鍵，排著的延遲開跑／自動匹配已作廢；之後不再自動開跑或匹配，直到在主介面重新勾選「啟用」、勾選自動循環、按「開始」、「立刻匹配」或「解除急停」。設定不變。");
	}

	/// <summary>使用者手動重新開始時呼叫：解除急停閘。只在主執行緒呼叫。</summary>
	internal static void ClearStopLatch(string why) {
		if (!StopLatched) return;
		StopLatched = false;
		Log.Info($"[StopAll] 急停已解除（{why}）");
	}

	/// <summary>主介面「開始」「立刻匹配」：開始本次執行並解除急停閘。只在主執行緒呼叫。</summary>
	internal static void StartSession(string why) {
		ClearStopLatch(why);
		if (SessionActive) return;
		SessionActive = true;
		_hotbarNoticeShown = _directDriveNoticeShown = false;
		// 「本次」戰績跨重新載入延續，直到按「停止」；停過之後的第一次開始才重算。
		if (Configuration.RunTally.Ended) {
			Configuration.RunTally.Reset(DateTimeOffset.Now.ToUnixTimeSeconds());
			Configuration.Save();
		}
		Log.Info($"[Session] 本次執行開始（{why}）");
	}

	/// <summary>主介面「停止」或取消「啟用」：結束本次執行、作廢排著的延遲開跑／匹配、放開按著的鍵。設定只動「本次」戰績的結束標記。只在主執行緒呼叫。</summary>
	internal static void StopSession(string why) {
		var was = SessionActive;
		SessionActive = false;
		DelayTicket.Advance();
		isRunning = false;
		ReleaseHeldKeys();
		if (!was) return;
		Configuration.RunTally.Ended = true;
		Configuration.Save();
		Log.Info($"[Session] 本次執行結束（{why}）");
	}

	/// <summary>主介面「開始」：人在賽道上就當場開跑，在循環區域且勾了自動循環就報名。</summary>
	internal static void StartFromUi() {
		StartSession("按下「開始」");
		if (InRace()) isRunning = true;
		else if (Configuration.AutoDuty && InAutoDutyTerritory()) RequestRace();
	}

	/// <summary>
	/// 清除紀錄：跳躍校正（回出廠值＝實測中位數）、本次／累計戰績、最近 10 場、賽道記憶（含這一場還沒存的）、上一場結果與配速耗量。
	/// 開關、按鍵、等待秒數等設定不動。建構子與主執行緒呼叫。
	/// </summary>
	internal static void ResetRecords(string why) {
		var defaults = new MConfiguration();
		var oldPeak = Configuration.JumpPeakTime;
		var oldHeight = Configuration.JumpPeakHeight;
		var races = Configuration.TotalTally.Races;
		var history = Configuration.RaceHistory.Count;
		var now = DateTimeOffset.Now.ToUnixTimeSeconds();
		Configuration.JumpPeakTime = defaults.JumpPeakTime;
		Configuration.JumpPeakHeight = defaults.JumpPeakHeight;
		_jumpCalibrationDirty = false;
		Configuration.RunTally.Reset(now);
		Configuration.RunTally.Ended = !SessionActive;
		Configuration.TotalTally.Reset(now);
		Configuration.RaceHistory.Clear();
		Configuration.RecordsResetGen = MConfiguration.CurrentRecordsResetGen;
		_lastCruiseDrain = RaceTactics.DefaultCruiseDrain;
		_lastSprintDrain = RaceTactics.DefaultSprintDrain;
		LastResultTableValid = LastResultSeen = false;
		LastResultRecord = null;
		LastRaceExpGain = 0;
		TrackMemory.ClearAll();
		Configuration.Save();
		Log.Information($"[Records] 已清除紀錄（{why}）：跳躍峰值時間 {oldPeak:F2}→{Configuration.JumpPeakTime:F2} 秒、高度 {oldHeight:F2}→{Configuration.JumpPeakHeight:F2}、累計戰績 {races} 場、最近 {history} 場、賽道記憶、配速耗量");
	}

	internal static bool InAutoDutyTerritory() => Configuration.AutoDutyTerritory.Split('|').Contains(ClientState.TerritoryType.ToString());

	private static int PRESS_TIME => Configuration.PressMs * 10000;

	// 單調時鐘，單位沿用 100 奈秒刻度（和 PRESS_TIME 與各處冷卻常數同單位）；系統時間被調動也不會卡鍵。
	private static readonly double MonoTickScale = (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency;
	private static long NowTicks() => (long)(Stopwatch.GetTimestamp() * MonoTickScale);

	internal static MConfiguration Configuration { get; private set; } = null!;
	[PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
	[PluginService] internal static IPluginLog Log { get; set; } = null!;
	[PluginService] private static ICommandManager CommandManager { get; set; } = null!;
	[PluginService] private static IFramework Framework { get; set; } = null!;
	[PluginService] internal static IObjectTable ObjectTable { get; set; } = null!;
	[PluginService] internal static IClientState ClientState { get; private set; } = null!;
	[PluginService] internal static IGameGui GameGui { get; private set; } = null!;
	[PluginService] private static IAddonLifecycle AddonLifecycle { get; set; } = null!;
	[PluginService] internal static IDataManager DataManager { get; private set; } = null!;
[PluginService] private static IChatGui ChatGui { get; set; } = null!;
	[PluginService] private static ISigScanner SigScanner { get; set; } = null!;
	[PluginService] private static IGameInteropProvider GameInterop { get; set; } = null!;

	private static byte _lastRank;

	public void Dispose() {
		_stopAllProvider?.UnregisterAction();
		// 排著的延遲動作不會隨卸載取消，靠作廢票讓它們到期時不做事。
		DelayTicket.Advance();
		// 關遊戲時 Dispose 可能被就地叫在別的執行緒上：跨執行緒 SendMessage 會等主執行緒，刻意不送。
		if (Framework.IsInFrameworkUpdateThread) ReleaseHeldKeys();
		WindowSystem.RemoveAllWindows();
		CommandManager.RemoveHandler("/lc");
		CommandManager.RemoveHandler("/latihaschocobo");
		ClientState.TerritoryChanged -= TerritoryChanged;
		ClientState.Logout -= OnLogout;
		Framework.Update -= Press;
		RaceDirectDrive.Dispose();
		SaveJumpCalibration();
		AddonPressGuard.Detach(Framework);
	}

	[DllImport("user32.dll")]
	private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern bool SetForegroundWindow(IntPtr hWnd);

	// player 由呼叫端傳入這一幀已經驗過的 LocalPlayer。
	public static Direction GetTargetSide(IGameObject player, IGameObject target) =>
		EvalSide(player.Position, player.Rotation, target.BaseId, target.Position, out _, out _);

	/// <summary>
	/// 壞物件：回物件在哪一側（呼叫端往反方向閃）或 FrontUp（起跳）；好物件：回要往哪側轉、Front（直走去撿）或 FrontUp。
	/// <paramref name="fwd"/>／<paramref name="lat"/>＝物件在車頭前方的距離與橫向偏移（右為正），不論結果都會填。規則表見 docs/research/latihaschocobo-tactics-20261222.md。
	/// </summary>
	internal static Direction EvalSide(Vector3 playerPos, float rotation, uint baseId, Vector3 targetPos, out float fwd, out float lat) {
		fwd = lat = 0f;
		var isBad = BadObjectType.ContainsKey(baseId);
		if (!isBad && !GoodObjectType.ContainsKey(baseId)) return Direction.InValid;
		var forwardDir = new Vector2((float)Math.Sin(rotation), (float)Math.Cos(rotation));
		var toTargetDir = new Vector2(targetPos.X - playerPos.X, targetPos.Z - playerPos.Z);
		fwd = forwardDir.X * toTargetDir.X + forwardDir.Y * toTargetDir.Y;
		lat = forwardDir.X * toTargetDir.Y - forwardDir.Y * toTargetDir.X;
		var zDiff = targetPos.Y - playerPos.Y;
		if (zDiff < -4 || !(fwd > 0)) return Direction.InValid;
		var distance = Vector3.Distance(playerPos, targetPos);
		var angleDeg = 0f;
		if (toTargetDir.LengthSquared() > 0) {
			var cosTheta = Math.Clamp(Vector2.Dot(forwardDir, Vector2.Normalize(toTargetDir)), -1f, 1f);
			angleDeg = (float)(Math.Acos(cosTheta) * 180 / Math.PI);
		}
		var confirmed = TrackMemory.IsConfirmed(ClientState.TerritoryType, baseId, targetPos);
		if (!isBad) {
			// 橫向在判定內直走、改得來才轉、時間不夠就不管；高處的東西在最高點對準時起跳。
			if (MathF.Abs(lat) <= RaceAvoid.PickHalfWidth && zDiff > 2 && fwd < RaceAvoid.JumpLead(CurrentSpeed, Configuration.JumpPeakTime, 0f)) return Direction.FrontUp;
			var reach = confirmed ? 45f : (Configuration.MaxLevelMode ? 30f : 22f);
			var locked = _pickLockKey == TrapKey(baseId, targetPos);
			return RaceAvoid.PickUp(fwd, lat, CurrentSpeed, reach, locked, locked && _pickLockHold) switch {
				RaceAvoid.Pick.Hold => Direction.Front,
				RaceAvoid.Pick.Left => Direction.Left,
				RaceAvoid.Pick.Right => Direction.Right,
				_ => Direction.InValid,
			};
		}
		var clearance = RaceAvoid.Clearance(baseId);
		var latched = _trapLatchKey == TrapKey(baseId, targetPos) && NowTicks() - _trapLatchTicks < 15_000_000L;
		var offset = MathF.Abs(lat);
		// 離車頭線夠遠就不是擋路的陷阱（舊版只看前方距離，連旁邊的也閃，把路線上的寶箱讓掉）；閃的途中多給 ExitMargin 才放手。
		if (offset >= clearance + (latched ? RaceAvoid.ExitMargin : 0f)) return Direction.InValid;
		var floor = confirmed ? (Configuration.MaxLevelMode ? 26f : 20f) : (Configuration.MaxLevelMode ? 20f : 15f);
		if (distance > RaceAvoid.TrapTrigger(CurrentSpeed, MathF.Max(0f, clearance - offset), floor)) return Direction.InValid;
		if (baseId == 2005040) {
			// 陷阱在坡上（yDiff > 0）：需要更早起跳，因為最高點有效高度被坡度消耗
			var slopeFactor = Configuration.JumpPeakHeight > 0.1f ? Math.Clamp(zDiff / Configuration.JumpPeakHeight, -0.5f, 1f) : 0f;
			if (distance < RaceAvoid.JumpLead(CurrentSpeed, Configuration.JumpPeakTime, slopeFactor) && angleDeg < (confirmed ? 40f : 25f))
				return Direction.FrontUp;
		}
		if (latched) return _trapLatchSide;
		return lat >= 0f ? Direction.Right : Direction.Left;
	}

	// 閃避中的陷阱（鍵＝種類＋四捨五入的位置；移動怪只認種類）與當時選的側，1.5 秒內沿用，免得物件正前方時左右抖動。
	private static long _trapLatchKey = -1, _trapLatchTicks;
	private static Direction _trapLatchSide;
	private static readonly List<(float X, float Z, float R)> _trapBuf = new(16);
	private static readonly List<(uint Id, Vector3 Pos)> _goodBuf = new(32);
	// 去撿的目標鎖到通過或放棄為止（同 TrapKey）；_pickLockHold＝上一幀對它是直走。
	private static long _pickLockKey = -1;
	private static bool _pickLockHold;
	// 同一個物件同一種決定一場只記一次（舊版只比上一行，兩個物件交錯就每幀一行）。
	private static readonly HashSet<(uint, long, int, string)> _avoidLogged = new();
	// 跳過的物件：落地前與同一個物件都不再起跳。
	private static long _jumpKey = -1;
	// 起跳後這段時間內不再起跳（多半還在空中）；之後就算弧線還在錄（最長 4 秒逾時）也可以跳下一個。
	private const long JumpRearmTicks = 12_000_000L;
	private static long _jumpStartTicks;
	// 跳後 2 秒的代價診斷（每跳一行 Information）：起跳時速度、之後最低速度、新出現的狀態。_jumpCostUntil＝0 表示沒有在量。
	private const long JumpCostTicks = 20_000_000L;
	private static long _jumpCostUntil, _jumpCostStart;
	private static float _jumpCostSpeed0, _jumpCostMinSpeed;
	private static string _jumpCostWhat = "";
	private static readonly uint[] _jumpCostBase = new uint[64], _jumpCostNew = new uint[4];
	private static int _jumpCostBaseN, _jumpCostNewN;

	/// <summary>進賽道時呼叫：清掉上一場的鎖定、跳躍與 [Avoid] 記錄。</summary>
	private static void ResetRaceSteering() {
		_pickLockKey = -1;
		_pickLockHold = false;
		_avoidLogged.Clear();
		_jumpRecording = false;
		_jumpKey = -1;
		_jumpCostUntil = 0;
		_jumpGate.Reset();
		_jumpDeferKey = -1;
		_trapMode = TrapPlan.None;
		_rowLoggedKey = -1;
	}

	private enum TrapPlan { None, Hold, Jump, EdgeLeft, EdgeRight }

	// 這一幀前方的地面陷阱（物件掃描時填，只在當幀用）：前方距離／橫向／判定半徑、種類、位置。
	private static readonly RaceAvoid.TrapSeen[] _rowSeen = new RaceAvoid.TrapSeen[RaceAvoid.MaxRowTraps];
	private static readonly uint[] _rowIds = new uint[RaceAvoid.MaxRowTraps];
	private static readonly Vector3[] _rowPos = new Vector3[RaceAvoid.MaxRowTraps];
	private static int _rowN;
	// 全寬排（Hold）或連續段（Edge*）一旦判定就維持到通過最後一個陷阱（陷阱不會動，存位置不存物件）或逾時，免得逐幀翻轉。
	private const int MaxChain = 8;
	private static TrapPlan _trapMode;
	private static long _trapModeUntil, _rowLoggedKey = -1;
	private static readonly Vector3[] _modePos = new Vector3[MaxChain];
	private static readonly uint[] _modeIds = new uint[MaxChain];
	private static readonly bool[] _modePassed = new bool[MaxChain];
	private static readonly long[] _modeKeys = new long[MaxChain];
	private static int _modeN;
	private static readonly int[] _chainIdx = new int[MaxChain];

	private static void PlayerFrame(Vector3 playerPos, Vector2 fwdDir, Vector3 p, out float fwd, out float lat) {
		var dx = p.X - playerPos.X;
		var dz = p.Z - playerPos.Z;
		fwd = fwdDir.X * dx + fwdDir.Y * dz;
		lat = fwdDir.X * dz - fwdDir.Y * dx;
	}

	/// <summary>
	/// 擋路的地面陷阱是「全寬排」或「直線連續段」時接手：回 Hold（不轉向）、EdgeLeft／EdgeRight（貼邊界）、Jump（<paramref name="jumpIdx"/>＝要跳的那個，
	/// 索引進 _rowSeen 等）；都不是回 None（照舊閃避）。賽道寬不知道（沒有內建路線）就不判全寬排。只在主執行緒呼叫。
	/// </summary>
	private static TrapPlan PlanTraps(Vector3 playerPos, float playerRot, long now, out int jumpIdx) {
		jumpIdx = -1;
		var fwdDir = new Vector2(MathF.Sin(playerRot), MathF.Cos(playerRot));
		var v = CurrentSpeed;
		// 最近的擋路地面陷阱（橫向在判定內）。
		var block = -1;
		for (var i = 0; i < _rowN; i++)
			if (MathF.Abs(_rowSeen[i].Lat) < _rowSeen[i].R && (block < 0 || _rowSeen[i].Fwd < _rowSeen[block].Fwd)) block = i;
		var lead = 0f;
		if (block >= 0 && _rowIds[block] == 2005039) {
			lead = RaceAvoid.SlowTrapLead(v);
		} else if (block >= 0) {
			var dy = _rowPos[block].Y - playerPos.Y;
			var slope = Configuration.JumpPeakHeight > 0.1f ? Math.Clamp(dy / Configuration.JumpPeakHeight, -0.5f, 1f) : 0f;
			lead = RaceAvoid.JumpLead(v, Configuration.JumpPeakTime, slope);
		}
		if (_trapMode != TrapPlan.None) {
			TickTrapMode(playerPos, fwdDir, v, now);
			if (_trapMode != TrapPlan.None) {
				if (block >= 0 && _rowSeen[block].Fwd <= lead) {
					jumpIdx = block;
					return TrapPlan.Jump;
				}
				return _trapMode;
			}
		}
		if (block < 0) return TrapPlan.None;
		var seen = new ReadOnlySpan<RaceAvoid.TrapSeen>(_rowSeen, 0, _rowN);
		var b = _rowSeen[block];
		var hasSpan = _route.LateralSpanAt(_rowPos[block], playerPos, fwdDir, out var laneMin, out var laneMax);
		// 直線連續段：第一個在 TriggerMax 內就開始貼邊。
		if (b.Fwd <= RaceAvoid.TriggerMax) {
			var spacing = RaceAvoid.ChainSpacing(v, Configuration.JumpPeakTime);
			var n = RaceAvoid.FindChain(seen, block, spacing, _chainIdx);
			if (n >= 2) {
				var last = _rowSeen[_chainIdx[n - 1]];
				var leftRoom = hasSpan ? (b.Lat - b.R) - (laneMin - RaceAvoid.EdgeMargin) : float.NaN;
				var rightRoom = hasSpan ? (laneMax + RaceAvoid.EdgeMargin) - (b.Lat + b.R) : float.NaN;
				// 預設貼左（使用者指定）；只有陷阱明顯偏左、右側寬出 ChainSideBias 以上才貼右。
				var edge = hasSpan && rightRoom > leftRoom + RaceAvoid.ChainSideBias ? TrapPlan.EdgeRight : TrapPlan.EdgeLeft;
				Log.Information($"[Avoid] 連續陷阱→靠{(edge == TrapPlan.EdgeLeft ? "左" : "右")}＋跳：{n} 個、段長 {last.Fwd - b.Fwd:F1} 米（間距上限 {spacing:F0} 米）、前方 {b.Fwd:F1} 米、陷阱橫向 {b.Lat:+0.0;-0.0;0.0}～{last.Lat:+0.0;-0.0;0.0}、左側剩餘寬度 {(float.IsNaN(leftRoom) ? "?" : $"{leftRoom:F1}")} 米、右側 {(float.IsNaN(rightRoom) ? "?" : $"{rightRoom:F1}")} 米（車道最外側 {(hasSpan ? $"{laneMin:+0.0;-0.0;0.0}～{laneMax:+0.0;-0.0;0.0}" : "?")} 再外推 {RaceAvoid.EdgeMargin:F1}，到陷阱判定邊 {b.R:F1}；負＝貼邊後仍擋路要跳）、速度 {v:F1} u/s");
				StartTrapMode(edge, n, _chainIdx, b.Fwd, last.Fwd, v, now);
				return b.Fwd <= lead ? JumpOn(block, out jumpIdx) : edge;
			}
		}
		// 全寬排：在原本會開始閃的距離內才判（不早於起跳距離）。
		var look = MathF.Max(RaceAvoid.TrapTrigger(v, MathF.Max(0f, b.R - MathF.Abs(b.Lat)), Configuration.MaxLevelMode ? 20f : 15f), lead + 2f);
		if (!hasSpan || b.Fwd > look) return TrapPlan.None;
		var left = laneMin - RaceAvoid.EdgeMargin;
		var right = laneMax + RaceAvoid.EdgeMargin;
		if (!RaceAvoid.IsFullWidthRow(seen, block, left, right, out var gap, out var members)) return TrapPlan.None;
		var key = TrapKey(_rowIds[block], _rowPos[block]);
		if (_rowLoggedKey != key) {
			_rowLoggedKey = key;
			Log.Information($"[Avoid] 全寬陷阱→改跳：前方 {b.Fwd:F1} 米、這排 {members} 個、賽道寬 {right - left:F1} 米（車道 {laneMin:+0.0;-0.0;0.0}～{laneMax:+0.0;-0.0;0.0} 各外推 {RaceAvoid.EdgeMargin:F1}）、扣掉判定半徑後最大空隙 {gap:F1} 米（需 {RaceAvoid.MinGap:F1}）、速度 {v:F1} u/s、起跳距離 {lead:F1} 米");
		}
		// 同一排的成員一起記，通過最遠的那個才結束。
		var rowN = 0;
		var farFwd = b.Fwd;
		for (var i = 0; i < _rowN && rowN < MaxChain; i++) {
			if (MathF.Abs(_rowSeen[i].Fwd - b.Fwd) > RaceAvoid.RowDepth) continue;
			_chainIdx[rowN++] = i;
			farFwd = MathF.Max(farFwd, _rowSeen[i].Fwd);
		}
		StartTrapMode(TrapPlan.Hold, rowN, _chainIdx, b.Fwd, farFwd, v, now);
		return b.Fwd <= lead ? JumpOn(block, out jumpIdx) : TrapPlan.Hold;
	}

	private static TrapPlan JumpOn(int idx, out int jumpIdx) {
		jumpIdx = idx;
		return TrapPlan.Jump;
	}

	private static void StartTrapMode(TrapPlan mode, int n, int[] idx, float firstFwd, float lastFwd, float speed, long now) {
		_trapMode = mode;
		_modeN = n;
		for (var i = 0; i < n; i++) {
			var k = idx[i];
			_modePos[i] = _rowPos[k];
			_modeIds[i] = _rowIds[k];
			_modeKeys[i] = TrapKey(_rowIds[k], _rowPos[k]);
			_modePassed[i] = false;
		}
		// 逾時保險：以目前速度（不低於 3 u/s）跑到最後一個再加 3 秒。
		_trapModeUntil = now + (long)((lastFwd / MathF.Max(speed, RaceAvoid.MinSpeed) + 3f) * 10_000_000f);
	}

	// 逐個記通過（連續段每個一行：橫向、有沒有跳），全部通過或逾時就結束接手。
	private static void TickTrapMode(Vector3 playerPos, Vector2 fwdDir, float speed, long now) {
		var left = 0;
		for (var i = 0; i < _modeN; i++) {
			if (_modePassed[i]) continue;
			PlayerFrame(playerPos, fwdDir, _modePos[i], out var f, out var l);
			if (f > 0f) {
				left++;
				continue;
			}
			_modePassed[i] = true;
			if (_trapMode != TrapPlan.Hold)
				Log.Information($"[Avoid] 連續陷阱：通過第 {i + 1}/{_modeN} 個（{RaceAvoid.KindName(_modeIds[i])}），橫向 {l:+0.0;-0.0;0.0} 米（判定 {RaceAvoid.Clearance(_modeIds[i]):F1}）、{(_jumpKey == _modeKeys[i] ? "跳了" : "沒跳")}、速度 {speed:F1} u/s");
		}
		if (left == 0 || now > _trapModeUntil) {
			if (left > 0) Log.Information($"[Avoid] {(_trapMode == TrapPlan.Hold ? "全寬陷阱" : "連續陷阱")}接手逾時結束：還有 {left} 個沒通過");
			_trapMode = TrapPlan.None;
		}
	}

	private static string HoldText(JumpGate.Hold hold) => hold == JumpGate.Hold.Airborne
		? "上一跳還沒落地（空中按跳躍遊戲不起跳）"
		: "按下時 Y 正在下降（下降中按下的跳躍實機沒離地過）";

	// 延後中的物件不再是起跳對象（通過、改閃、換了別的物件）：記一行等了多久、為什麼延。
	private static void DropJumpDefer(long now, string why) {
		Log.Information($"[Jump] 延後起跳後放棄：等了 {(now - _jumpDeferSince) / 10_000_000f:F2} 秒、原因 {HoldText(_jumpDeferHold)}；{why}");
		_jumpDeferKey = -1;
	}

	// 一筆跳躍弧線結束（落地、沒離地、逾時、被下一跳取代）：真的跳起來才校正，記本場次數與一行 log。
	private static void FinishJumpRecord() {
		_jumpRecording = false;
		var outcome = _jumpArc.Result;
		var lifted = _jumpArc.Lifted && _jumpArc.PeakSec > 0.1f;
		var calibrate = _jumpArc.Calibratable;
		if (calibrate) {
			// 指數移動平均，避免單次異常影響
			Configuration.JumpPeakTime = Configuration.JumpPeakTime * 0.7f + _jumpArc.PeakSec * 0.3f;
			Configuration.JumpPeakHeight = Configuration.JumpPeakHeight * 0.7f + _jumpArc.PeakHeight * 0.3f;
			_jumpCalibrationDirty = true;
		}
		var mode = _jumpDirect ? 0 : 1;
		_raceJumps[mode]++;
		if (lifted) _raceJumpsLifted[mode]++;
		var what = outcome switch {
			JumpArc.Outcome.Landed => "落地",
			JumpArc.Outcome.NoLift => "沒離地（1 秒內沒升高，截止時還在升高最多等到 1.5 秒）",
			JumpArc.Outcome.Superseded => "下一跳開始，這筆提早結束",
			_ => "逾時（4 秒 Y 沒回到起跳高度）",
		};
		Log.Information($"[Jump] {what}：{(_jumpDirect ? "直送" : "送鍵")}、離地（高出 0.3）{(_jumpArc.LiftSec < 0 ? "-" : $"{_jumpArc.LiftSec:F2} 秒")}、最高點 {_jumpArc.PeakSec:F2} 秒、高 {_jumpArc.PeakHeight:F1}、之後下降 {_jumpArc.Fall:F1}（{(calibrate ? "跳起來了，計入校正" : lifted ? $"跳起來了，但最高點晚於 {JumpArc.CalibrateMaxPeakSec:F1} 秒不像單純跳躍，不計入校正" : "不計")}）；校正後 {Configuration.JumpPeakTime:F2} 秒／{Configuration.JumpPeakHeight:F1}");
	}

	private static unsafe void BeginJumpCost(IGameObject player, long now, bool overTrap, uint objId) {
		if (_jumpCostUntil != 0) LogJumpCost(now);
		_jumpCostStart = now;
		_jumpCostUntil = now + JumpCostTicks;
		_jumpCostSpeed0 = _jumpCostMinSpeed = CurrentSpeed;
		_jumpCostWhat = $"{(overTrap ? "跳過" : "高處的")}{RaceAvoid.KindName(objId)}";
		_jumpCostBaseN = _jumpCostNewN = 0;
		var addr = player.Address;
		if (addr == nint.Zero) return;
		foreach (ref readonly var st in ((FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara*)addr)->StatusManager.Status)
			if (st.StatusId != 0 && _jumpCostBaseN < _jumpCostBase.Length) _jumpCostBase[_jumpCostBaseN++] = st.StatusId;
	}

	// 每幀（量測期間）：記最低速度與起跳後才出現的狀態（例如撞到陷阱的眩暈）；到 2 秒記一行。
	private static unsafe void TickJumpCost(IGameObject player, long now) {
		if (CurrentSpeed < _jumpCostMinSpeed) _jumpCostMinSpeed = CurrentSpeed;
		var addr = player.Address;
		if (addr != nint.Zero) {
			foreach (ref readonly var st in ((FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara*)addr)->StatusManager.Status) {
				var id = st.StatusId;
				if (id == 0 || Array.IndexOf(_jumpCostBase, id, 0, _jumpCostBaseN) >= 0 || Array.IndexOf(_jumpCostNew, id, 0, _jumpCostNewN) >= 0) continue;
				if (_jumpCostNewN < _jumpCostNew.Length) _jumpCostNew[_jumpCostNewN++] = id;
			}
		}
		if (now >= _jumpCostUntil) LogJumpCost(now);
	}

	private static void LogJumpCost(long now) {
		_jumpCostUntil = 0;
		var drop = _jumpCostSpeed0 > 0.5f ? (_jumpCostSpeed0 - _jumpCostMinSpeed) / _jumpCostSpeed0 * 100f : 0f;
		var statuses = "無";
		if (_jumpCostNewN > 0) {
			var sb = new System.Text.StringBuilder();
			for (var i = 0; i < _jumpCostNewN; i++) {
				var id = _jumpCostNew[i];
				var name = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>().GetRowOrDefault(id)?.Name.ExtractText();
				sb.Append(i == 0 ? "" : "、").Append(string.IsNullOrEmpty(name) ? "?" : name).Append('（').Append(id).Append('）');
			}
			statuses = sb.ToString();
		}
		Log.Information($"[Jump] 跳後 {(now - _jumpCostStart) / 10_000_000f:F1} 秒（{_jumpCostWhat}）：速度 {_jumpCostSpeed0:F1} → 最低 {_jumpCostMinSpeed:F1} u/s（跌 {drop:F0}%）、起跳後新出現的狀態：{statuses}");
	}

	private static long TrapKey(uint baseId, Vector3 pos) =>
		baseId == 3596 ? baseId : ((long)baseId << 40) ^ (((long)MathF.Round(pos.X) & 0xFFFFF) << 20) ^ ((long)MathF.Round(pos.Z) & 0xFFFFF);

	private static bool TrapNearPath(Vector3 from, Vector3 to) {
		foreach (var (x, z, r) in _trapBuf)
			if (RaceAvoid.PathBlocked(from.X, from.Z, to.X, to.Z, x, z, r)) return true;
		return false;
	}

	// kind：0 閃避、1 去撿、2 不撿。<paramref name="ent"/>＝移動障礙怪的 EntityId（位置不能當身分）。
	private static void LogAvoid(uint id, Vector3 pos, int kind, float fwd, float lat, string action, float clear = 0f, uint ent = 0) {
		if (_avoidLogged.Count >= 4096) _avoidLogged.Clear();
		if (!_avoidLogged.Add((id, id == 3596 ? ent : TrapKey(id, pos), kind, action))) return;
		var name = RaceAvoid.KindName(id);
		var v = CurrentSpeed;
		var need = Math.Max(0f, clear - MathF.Abs(lat));
		if (kind == 0)
			Log.Information($"[Avoid] 閃避{name}（{action}）：前方 {fwd:F1} 米、橫向 {lat:+0.0;-0.0;0.0} 米（判定 {clear:F1}）、速度 {v:F1} u/s、橫移所需 {need:F1} 米、觸發距離 {RaceAvoid.TrapTrigger(v, need, 0f):F1} 米");
		else if (kind == 1)
			Log.Information($"[Avoid] 改道去撿{name}（{action}）：前方 {fwd:F1} 米、橫向 {lat:+0.0;-0.0;0.0} 米、速度 {v:F1} u/s、橫移 {Math.Max(0f, MathF.Abs(lat) - RaceAvoid.PickHalfWidth):F1} 米");
		else
			Log.Information($"[Avoid] 不撿{name}：{action}（前方 {fwd:F1} 米、橫向 {lat:+0.0;-0.0;0.0} 米、速度 {v:F1} u/s）");
	}

	// 填進呼叫端的重用清單（每幀 Draw 呼叫；清單只在當幀使用，不跨幀解參包裝）。
	internal static List<IGameObject> GetEventObjects(List<IGameObject> into) {
		into.Clear();
		var player = ObjectTable.LocalPlayer;
		if (player is null) return into;
		var playerPos = player.Position;
		foreach (var obj in ObjectTable)
			if (obj.ObjectKind == ObjectKind.EventObj && Vector3.Distance(playerPos, obj.Position) < 75)
				into.Add(obj);
		return into;
	}

	internal static List<IGameObject> GetNearbyObjects(List<IGameObject> into, float range = 50f) {
		into.Clear();
		var player = ObjectTable.LocalPlayer;
		if (player is null) return into;
		var playerPos = player.Position;
		foreach (var obj in ObjectTable)
			if (obj.ObjectKind != ObjectKind.Player && Vector3.Distance(playerPos, obj.Position) < range)
				into.Add(obj);
		return into;
	}

	// 每幀路徑上的例外記錄節流。
	// 三個呼叫點（CanUseItem／UpdateRaceParameter／UpdateRacePercent 的 catch）都住在 Framework.Update 裡，
	// 一旦開始丟例外就是**每幀**一行完整堆疊。以「呼叫點標籤＋例外型別＋訊息」當 key，**第一次一定放行**，
	// 之後同一個 key 最多每 30 秒記一行，並帶上這段期間被壓掉幾次（不然「只記一行」會被誤讀成「只發生一次」）。
	private const long LogThrottleTicks = 30 * 10_000_000L;
	private static readonly Dictionary<string, (long Last, int Suppressed)> _logThrottle = new();

	private static void LogThrottled(string tag, Exception e) {
		var key = $"{tag}|{e.GetType().Name}|{e.Message}";
		var now = NowTicks();
		if (_logThrottle.TryGetValue(key, out var st)) {
			if (now - st.Last < LogThrottleTicks) {
				_logThrottle[key] = (st.Last, st.Suppressed + 1);
				return;
			}
			_logThrottle[key] = (now, 0);
			Log.Warning(st.Suppressed > 0
				? $"[{tag}] {e}（過去 {LogThrottleTicks / 10_000_000L} 秒另有 {st.Suppressed} 次相同例外未記錄）"
				: $"[{tag}] {e}");
			return;
		}
		// 不同的例外訊息會各佔一個 key；設個上限免得極端情況下無限成長。
		// 滿了就整份清掉重來（下一次又是「第一次」，一定會記錄，不會靜默漏掉）。
		if (_logThrottle.Count >= 64) _logThrottle.Clear();
		_logThrottle[key] = (now, 0);
		Log.Warning($"[{tag}] {e}");
	}

	/// <summary>回 true＝這次真的送了按下。</summary>
	private static bool TryPress(int code, float percent = 1000) {
		var now = NowTicks();
		if (!PressTime.ContainsKey(code)) PressTime[code] = now;
		if (now - PressTime[code] <= PRESS_TIME) return false;
		PressTime[code] = now;
		if (!(percent > 100) && !(_random.NextDouble() * 100 < percent)) return false;
		KeyDown(code);
		return true;
	}

	// 送鍵一律走這兩支，HeldKeys 才知道哪些鍵還按著。
	// 直送模式下移動鍵只記成虛擬鍵（RaceDirectDrive），不送鍵。
	private static void KeyDown(int code) {
		if (RaceDirectDrive.TryKeyDown(code)) return;
		HeldKeys.MarkDown(code);
		SendMessage(mwh, WM_KEYDOWN, code, 0);
	}

	private static void KeyUp(int code) {
		if (RaceDirectDrive.TryKeyUp(code)) return;
		SendMessage(mwh, WM_KEYUP, code, 0);
		HeldKeys.MarkUp(code);
	}

	// 停止用：送鍵按著的放開＋虛擬鍵清空。
	private static void ReleaseHeldKeys() {
		ReleaseSentKeys();
		RaceDirectDrive.ClearKeys();
	}

	// 只補送「放開」，而且只給插件自己按下、還沒放開的鍵；沒有按著的鍵時什麼都不送。
	private static void ReleaseSentKeys() => HeldKeys.ReleaseAll(static code => SendMessage(mwh, WM_KEYUP, code, 0));

	/// <summary>設定開著才掛 HandleInput（只試一次）；UI 勾選時也會呼叫。只在主執行緒呼叫。</summary>
	internal static void EnsureDirectDrive() {
		if (Configuration.DirectMovement) RaceDirectDrive.Init(SigScanner, GameInterop);
	}

	internal static unsafe AtkResNode* FirstAtkUnitBaseByType(AtkUldManager UldManager, int type) {
		var node = FindFirstNodeByType(UldManager, type);
		if (node != null) return node;
		throw new Exception($"Failed to find BaseComponentNode: {type}");
	}

	/// <summary>
	/// 不丟例外版的 <see cref="FirstAtkUnitBaseByType(AtkUldManager,int)"/>：找不到回 <c>null</c>。
	/// <para>每幀路徑要用這個版本 —— 丟例外那版在「addon 還沒建好」的每一幀都會丟一次，
	/// 呼叫端接住後又記一行警告，等於每幀洗版。</para>
	/// <para>NodeListCount 可能在 NodeList 還沒配置時就非 0；節點陣列本身也可能有空洞。兩者都不解參考。</para>
	/// </summary>
	internal static unsafe AtkResNode* FindFirstNodeByType(AtkUldManager UldManager, int type) {
		if (UldManager.NodeList == null) return null;
		for (var i = 0; i < UldManager.NodeListCount; i++) {
			var Node = UldManager.NodeList[i];
			if (Node == null) continue;
			if ((int)Node->Type == type) return Node;
		}
		return null;
	}

	/// <summary>
	/// 安全地取節點底下的元件。
	/// <para>🔴 <c>GetComponent()</c> 是 <c>[MemberFunction]</c> 原生呼叫：對 null 節點呼叫即存取違規，
	/// 而且**元件還沒建好時它會回 null**，接著解 <c>-&gt;UldManager</c> 是第二個入口。
	/// AVE 是 .NET Core 的 corrupted-state exception，外圈 <c>try/catch</c> 完全攔不到。</para>
	/// </summary>
	internal static unsafe AtkComponentBase* ComponentOf(AtkResNode* node) => node == null ? null : node->GetComponent();

	/// <summary>
	/// 安全地取文字節點的字串，取不到一律回空字串。
	/// <para>🔴 <c>GetAsAtkTextNode()</c> 同樣是 <c>[MemberFunction]</c> 原生呼叫：對 null 節點呼叫即存取違規；
	/// 節點型別不符時回 null，再解 <c>-&gt;NodeText</c> 又是一個入口。</para>
	/// <para>回空字串是安全的失敗方向：既有的 <c>Contains</c> / <c>StartsWith</c> 判斷對空字串本來就是 false。</para>
	/// </summary>
	internal static unsafe string TextOfNode(AtkResNode* node) {
		if (node == null) return string.Empty;
		var textNode = node->GetAsAtkTextNode();
		return textNode == null ? string.Empty : textNode->NodeText.ToString();
	}

	/// <summary>
	/// 安全地取圖片節點目前使用的 <c>AtkTexture</c>，取不到回 <c>null</c>。節點本身由呼叫端驗非 null。
	/// <para>🔴 <c>PartsList-&gt;Parts</c> 是原生指標陣列，**只判空是半套**：
	/// <c>PartId</c> 越界讀到的是堆積垃圾不是 null，再解 <c>UldAsset</c> 就是存取違規。
	/// 上界的權威來源是 <c>AtkUldPartsList.PartCount</c>（<c>+0x4</c>）。</para>
	/// </summary>
	internal static unsafe AtkTexture* TextureOfImageNode(AtkImageNode* imageNode) {
		var partsList = imageNode->PartsList;
		if (partsList == null || partsList->Parts == null || imageNode->PartId >= partsList->PartCount) return null;
		var asset = partsList->Parts[imageNode->PartId].UldAsset;
		return asset == null ? null : &asset->AtkTexture;
	}

	/// <summary>
	/// 安全地取材質的檔名（原生記憶體上的位元組，只在當幀用），取不到回 <c>false</c>（和「檔名是空的」分開）。
	/// </summary>
	internal static unsafe bool TryTextureFileName(AtkTexture* texture, out ReadOnlySpan<byte> fileName) {
		fileName = default;
		if (texture == null || texture->TextureType != TextureType.Resource) return false;
		var resource = texture->Resource;
		if (resource == null || resource->TexFileResourceHandle == null) return false;
		fileName = resource->TexFileResourceHandle->ResourceHandle.FileName.AsSpan();
		return true;
	}

	// 三個多載都只收非 null 的節點，呼叫端不必再驗；這個多載的 root 由呼叫端保證非 null。
	internal static unsafe List<AtkResNodeWrapper> AllAtkUnitBaseByType(AtkResNode* root, int type) {
		List<AtkResNodeWrapper> result = [];
		var prevNode = root->ChildNode;
		while (prevNode != null) {
			if ((int)prevNode->Type == type) result.Add(new AtkResNodeWrapper(prevNode));
			prevNode = prevNode->PrevSiblingNode;
		}
		return result;
	}

	internal static unsafe List<AtkResNodeWrapper> AllAtkUnitBaseByType(AtkUnitBase* root, int type) =>
		root == null ? [] : AllAtkUnitBaseByType(root->UldManager, type);


	internal static unsafe List<AtkResNodeWrapper> AllAtkUnitBaseByType(AtkUldManager UldManager, int type) {
		List<AtkResNodeWrapper> result = [];
		if (UldManager.NodeList == null) return result;
		for (var i = 0; i < UldManager.NodeListCount; i++) {
			var Node = UldManager.NodeList[i];
			if (Node == null) continue;
			if ((int)Node->Type == type) result.Add(new AtkResNodeWrapper(Node));
		}
		return result;
	}

	internal static string CanUseItemDebug = "";
	private static TextureType? _canUseItemDebugType;
	private static string _canUseItemDebugTypeText = "";
	private static byte[] _canUseItemFile = [];
	private static string _canUseItemFileText = "";

	/// <summary>
	/// 判斷技能列第 1 格上是不是掛著可用的道具。
	/// <para>🔴 每幀路徑（<see cref="Press"/> 每一幀呼叫）。整條 <c>節點-&gt;元件-&gt;節點-&gt;元件…</c> 都是
	/// <c>[MemberFunction]</c> 原生呼叫，任一層回 null 之後繼續 <c>-&gt;</c> 就是攔不到的存取違規
	/// （AVE 是 corrupted-state exception，下面那圈 <c>try/catch</c> 對它完全無效）。
	/// 所以逐層驗，取不到就收斂成既有的「判斷不出來 ⇒ 回 false」，不動作也不記錄。</para>
	/// </summary>
	private static unsafe bool CanUseItem() {
		AtkImageNode* FinalImageNode = null;
		try {
			var _ActionBar = (AtkUnitBase*)GameGui.GetAddonByName("_ActionBar", 1).Address;
			if (_ActionBar == null || _ActionBar->UldManager.NodeList == null) { CanUseItemDebug = "(null)"; return false; }
			// 按鍵提示比位元組：單一 ASCII 字元的文字＝單一位元組（同 ReadRaceSlots），不每幀解碼成字串。
			var hint = KeyHintByte(Configuration.KC_1, (byte)'1');
			for (var i = 0; i < _ActionBar->UldManager.NodeListCount; i++) {
				var node = _ActionBar->UldManager.NodeList[i];
				if (node == null || (int)node->Type != 1005) continue;
				var slot = ComponentOf(node);
				if (slot == null) continue;
				var TextNode = FindFirstNodeByType(slot->UldManager, (int)NodeType.Text);
				if (HintOf(TextNode) != hint) continue;
				var dragDrop = ComponentOf(FindFirstNodeByType(slot->UldManager, 1002));
				if (dragDrop == null) break;
				var icon = ComponentOf(FindFirstNodeByType(dragDrop->UldManager, 1001));
				if (icon == null) break;
				var TmpFinalImageNode = FindFirstNodeByType(icon->UldManager, (int)NodeType.Image);
				if (TmpFinalImageNode == null) break;
				FinalImageNode = TmpFinalImageNode->GetAsAtkImageNode();
				break;
			}
			if (FinalImageNode == null) { CanUseItemDebug = "(null)"; return false; }
			var texture = TextureOfImageNode(FinalImageNode);
			if (texture == null) { CanUseItemDebug = "(parts)"; return false; }
			if (texture->TextureType != TextureType.Resource) {
				if (texture->TextureType != _canUseItemDebugType) {
					_canUseItemDebugType = texture->TextureType;
					_canUseItemDebugTypeText = $"(type={texture->TextureType})";
				}
				CanUseItemDebug = _canUseItemDebugTypeText;
				return false;
			}
			if (!TryTextureFileName(texture, out var fileName)) { CanUseItemDebug = "(res)"; return false; }
			// 顯示用字串只在檔名變了才重建；判斷直接比位元組（ASCII 子字串，與解碼後的 Contains 等價）。
			if (!fileName.SequenceEqual(_canUseItemFile)) {
				_canUseItemFile = fileName.ToArray();
				_canUseItemFileText = System.Text.Encoding.UTF8.GetString(fileName);
			}
			CanUseItemDebug = _canUseItemFileText;
			return fileName.IndexOf("070101"u8) < 0;
		} catch (Exception e) {
			LogThrottled("CanUseItem", e);
		}
		return false;
	}

	// 技能列按鍵提示是單一字元；推不出字元的鍵回 0（＝那一格認不出，照舊做法）。KC_1 推不出時由呼叫端給 "1"（道具格一向的退路）。
	private static byte KeyHintByte(int vk, byte fallback = 0) =>
		vk is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A ? (byte)vk : fallback;

	private static unsafe byte HintOf(AtkResNode* node) {
		if (node == null) return 0;
		var text = node->GetAsAtkTextNode();
		if (text == null) return 0;
		var span = text->NodeText.AsSpan();
		return span.Length == 1 ? span[0] : (byte)0;
	}

	// 與 CanUseItem 同一條節點鏈，逐層判空；讀不到回 -1。
	private static unsafe int SlotIconId(AtkComponentBase* slot) {
		var dragDrop = ComponentOf(FindFirstNodeByType(slot->UldManager, 1002));
		if (dragDrop == null) return -1;
		var icon = ComponentOf(FindFirstNodeByType(dragDrop->UldManager, 1001));
		if (icon == null) return -1;
		var imageNode = FindFirstNodeByType(icon->UldManager, (int)NodeType.Image);
		if (imageNode == null) return -1;
		var image = imageNode->GetAsAtkImageNode();
		if (image == null) return -1;
		var texture = TextureOfImageNode(image);
		if (texture == null || texture->TextureType != TextureType.Resource) return -1;
		var resource = texture->Resource;
		if (resource == null || resource->TexFileResourceHandle == null) return -1;
		return RaceTactics.ParseIconId(resource->TexFileResourceHandle->ResourceHandle.FileName.AsSpan());
	}

	/// <summary>
	/// 從技能列認出道具格（KC_1）與兩個能力格（KC_2、KC_3）的內容。🔴 每幀路徑：不配置、逐層判空、不跨幀留指標。
	/// </summary>
	private static unsafe void ReadRaceSlots() {
		SlotItem = -1;
		SlotAbility2 = SlotAbility3 = 0;
		SlotIcon3Raw = -2;
		try {
			var bar = (AtkUnitBase*)GameGui.GetAddonByName("_ActionBar", 1).Address;
			if (bar == null || bar->UldManager.NodeList == null) return;
			var h1 = KeyHintByte(Configuration.KC_1, (byte)'1');
			var h2 = KeyHintByte(Configuration.KC_2);
			var h3 = KeyHintByte(Configuration.KC_3);
			for (var i = 0; i < bar->UldManager.NodeListCount; i++) {
				var node = bar->UldManager.NodeList[i];
				if (node == null || (int)node->Type != 1005) continue;
				var slot = ComponentOf(node);
				if (slot == null) continue;
				var hint = HintOf(FindFirstNodeByType(slot->UldManager, (int)NodeType.Text));
				if (hint == 0 || hint != h1 && hint != h2 && hint != h3) continue;
				var icon = SlotIconId(slot);
				if (hint == h3) SlotIcon3Raw = icon;
				if (icon < 0) continue;
				if (hint == h1) SlotItem = RaceTactics.ItemFromIcon(icon);
				else if (hint == h2) SlotAbility2 = RaceTactics.AbilityFromIcon(icon);
				else SlotAbility3 = RaceTactics.AbilityFromIcon(icon);
			}
		} catch (Exception e) {
			SlotItem = -1;
			SlotAbility2 = SlotAbility3 = 0;
			LogThrottled("ReadRaceSlots", e);
		}
	}

	// 0＝可用、>0＝不可用（用過、封印等）、-1＝讀不到。CS 的 Instance() 解不出會擲可攔的例外。
	private static unsafe int AbilityActionStatus(int abilityId) {
		try {
			if (ActionManager.MemberFunctionPointers.GetActionStatus == null) return -1;
			var am = ActionManager.Instance();
			if (am == null) return -1;
			return (int)am->GetActionStatus(ActionType.ChocoboRaceAbility, (uint)abilityId);
		} catch (InvalidOperationException) {
			return -1;
		}
	}

	private static bool AbilityReady(int idx, int abilityId, long now, float progress) {
		if (abilityId <= 0 || !RaceTactics.IsActiveAbility(abilityId)) return false;
		if (!_actionStatusDistrust) {
			var st = AbilityActionStatus(abilityId);
			if (st == 0) { _actionStatusEverReady = true; return true; }
			if (st > 0) {
				if (_actionStatusEverReady || progress < 30) return false;
				_actionStatusDistrust = true;
				Log.Info($"[Tactics] 本場到進度 {progress:F0}%（剩餘 {RaceRemainingPct}%）遊戲都沒回報能力可用（狀態碼 {st}），改用「按過沒」判斷，按過的隔 20 秒再試");
			}
		}
		return !_abilityPressed[idx] || now - _abilityLastPress[idx] > 200_000_000L;
	}

	private static unsafe RaceStatus ReadRaceStatus(IGameObject player, out bool known) {
		known = false;
		var addr = player.Address;
		if (addr == nint.Zero) return RaceStatus.None;
		var result = RaceStatus.None;
		foreach (ref readonly var st in ((FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara*)addr)->StatusManager.Status)
			result |= RaceTactics.FromStatusId(st.StatusId);
		known = true;
		return result;
	}

	// 3705＝競賽陸行鳥；自己的那隻用擁有者或位置重疊排除。前後以玩家面向判。
	private static void ScanRaceObjects(IGameObject player, ref RaceSituation s) {
		var me = player.Position;
		var self = player.EntityId;
		var fwd = new Vector2(MathF.Sin(player.Rotation), MathF.Cos(player.Rotation));
		foreach (var obj in ObjectTable) {
			var isRival = obj.ObjectKind == ObjectKind.BattleNpc && obj.BaseId == 3705;
			var isCoffer = obj.ObjectKind == ObjectKind.EventObj && obj.BaseId is 2005024 or 2005025;
			if (!isRival && !isCoffer) continue;
			var rel = new Vector2(obj.Position.X - me.X, obj.Position.Z - me.Z);
			var dist = rel.Length();
			var ahead = Vector2.Dot(fwd, rel);
			var lateral = MathF.Abs(fwd.X * rel.Y - fwd.Y * rel.X);
			if (isCoffer) {
				if (ahead > 0 && dist <= RaceTactics.CofferRange && lateral <= RaceTactics.CofferLateral) s.CofferAhead = true;
				continue;
			}
			if (dist < 0.5f || self != 0 && obj.OwnerId == self) continue;
			if (dist <= RaceTactics.NearRange) s.RivalsNear++;
			if (ahead > 0 && dist <= RaceTactics.AheadRange) s.RivalAhead = true;
			if (ahead > 0 && ahead <= RaceTactics.AheadCloseRange && lateral <= RaceTactics.AheadCloseLateral) s.RivalAheadClose = true;
			if (ahead < 0 && dist <= RaceTactics.BehindRange) s.RivalBehindNear = true;
			if (ahead < 0 && dist <= RaceTactics.AheadRange) s.RivalBehind = true;
		}
	}

	/// <summary>
	/// 看時機使用道具與能力。回傳值＝技能 2 是否照舊做法按（只有 2 號格認不出時才用得到）。
	/// </summary>
	private static bool TickTactics(IGameObject player, float progress, RaceStatus status, bool statusKnown, long now, bool smartItem, bool legacySkill2, bool direct, bool canSendKeys) {
		var s = new RaceSituation { Hp = HpPercent, Progress = progress, SpeedHigh = speedHigh, Status = status, StatusKnown = statusKnown };
		_raceStatusSeen |= s.Status;
		// 每次出現記一行（帶時間），才能和陷阱通過、對手道具對時；讀不到狀態的幀不更新，免得讀回來時誤記成新出現。
		if (statusKnown) {
			var rose = s.Status & ~_raceStatusPrev;
			_raceStatusPrev = s.Status;
			if (rose != RaceStatus.None)
				Log.Information($"[Tactics] 賽鳥狀態出現：{rose}、進度 {ProgressText(progress)}、體力 {(s.Hp < 0 ? "?" : $"{s.Hp:F0}%")}");
		}
		TrackSuperSprint(s);
		// 體力還沒讀到（進賽道到參數列出現之間）：不做任何決定，免得把 -1 當成體力見底。
		if (s.Hp < 0) return SlotAbility2 <= 0 && legacySkill2;
		ScanRaceObjects(player, ref s);
		if (SlotItem != _heldItemId) {
			_heldItemId = SlotItem;
			_heldItemSince = now;
		}
		s.HoldingItem = SlotItem > 0;
		s.ItemHeldSeconds = s.HoldingItem ? (now - _heldItemSince) / 10_000_000f : 0f;
		var ready2 = AbilityReady(0, SlotAbility2, now, progress);
		var ready3 = AbilityReady(1, SlotAbility3, now, progress);
		s.AnyAbilitySpent = _abilityPressed[0] && SlotAbility2 > 0 && !ready2 || _abilityPressed[1] && SlotAbility3 > 0 && !ready3;
		if (!_slotLayoutLogged && progress >= 10) {
			_slotLayoutLogged = true;
			Log.Info($"[Tactics] 本場技能列：道具格 {(SlotItem < 0 ? "認不出" : SlotItem.ToString())}、技能 2＝{AbilityLabel(SlotAbility2)}、技能 3＝{Skill3Label(direct)}（圖示 {SlotIcon3Raw}：-1＝讀不到材質、-2＝找不到按鍵 3 的格）；寵物熱鍵列 {PetHotbarSummary()}；技能 2 遊戲狀態碼 {(SlotAbility2 > 0 ? AbilityActionStatus(SlotAbility2) : -2)}（0＝可用、-1＝讀不到、-2＝沒查）；直接觸發熱鍵列 {(direct ? $"道具格 {RaceHotbar.ItemSlot}、技能格 {RaceHotbar.Ability2Slot}／{RaceHotbar.Ability3Slot}" : Configuration.DirectHotbar ? $"不可用（{RaceHotbar.LastStatus}）" : "關")}；陸行鳥 {ChocoboSummary()}");
			if (Configuration.DirectHotbar && RaceHotbar.LastStatus == RaceHotbar.ReadStatus.NoRaceSlots) HotbarFallbackNotice("熱鍵列上沒有賽鳥的道具或技能");
		}

		var item = smartItem ? RaceTactics.DecideItem(SlotItem, s) : TacticDecision.Wait;
		s.ItemWaiting = s.HoldingItem && !item.Use;
		LastSituation = s;
		LastItemDecision = item;
		LastAbilityReady[0] = ready2;
		LastAbilityReady[1] = ready3;
		LastSituationAt = Environment.TickCount64;
		if (item.Use && Configuration.AutoUseItem && now - _lastItemUse > 20_000_000L
		    && UseRaceSlot(Configuration.KC_1, 0, direct ? RaceHotbar.ItemSlot : -1, HotbarSlotType.ChocoboRaceItem, SlotItem, canSendKeys, now, out var itemVia)) {
			_lastItemUse = now;
			LogTactic("道具", ItemName(SlotItem), s, item.Reason, itemVia);
		}
		if (SlotAbility2 <= 0) return legacySkill2;
		TickAbilitySlot(0, SlotAbility2, Configuration.KC_2, direct ? RaceHotbar.Ability2Slot : -1, ready2, s, now, legacySkill2, canSendKeys);
		TickAbilitySlot(1, SlotAbility3, Configuration.KC_3, direct ? RaceHotbar.Ability3Slot : -1, ready3, s, now, false, canSendKeys);
		return false;
	}

	private static void TickAbilitySlot(int idx, int abilityId, int key, int hotbarIndex, bool ready, in RaceSituation s, long now, bool legacyCond, bool canSendKeys) {
		if (abilityId <= 0 || !ready) return;
		var d = RaceTactics.DecideAbility(abilityId, s);
		// 判斷不了（讀不到身上狀態）：2 號格照舊做法的條件，3 號格舊做法本來不按、維持不按。
		if (d.Fallback) d = legacyCond ? new TacticDecision(true, "讀不到身上狀態，照舊做法") : TacticDecision.Wait;
		if (!d.Use || now - _abilityLastPress[idx] < 20_000_000L) return;
		if (!UseRaceSlot(key, idx + 1, hotbarIndex, HotbarSlotType.ChocoboRaceAbility, abilityId, canSendKeys, now, out var via)) return;
		_abilityLastPress[idx] = now;
		_abilityPressed[idx] = true;
		if (idx == 0) LastPress2 = now;
		LogTactic(idx == 0 ? "技能 2" : "技能 3", AbilityLabel(abilityId), s, d.Reason, via);
	}

	/// <summary>
	/// 道具／技能的唯一送出點：熱鍵列那一格認得出就直接觸發（不需前景），否則送鍵（要 <paramref name="canSendKeys"/>）。
	/// 回 false＝這一幀沒送出，呼叫端不記「按過」。
	/// </summary>
	private static bool UseRaceSlot(int key, int kind, int hotbarIndex, HotbarSlotType type, int id, bool canSendKeys, long now, out string via) {
		if (hotbarIndex >= 0 && !_hbBroken[kind] && RaceHotbar.Execute(hotbarIndex, type, id)) {
			via = "熱鍵列";
			// 技能只在遊戲能力狀態可信時確認（用過會變成不可用）；不可信就不判、不會誤判成沒生效。
			if (kind == 0 || _actionStatusEverReady && !_actionStatusDistrust) {
				_hbPendingAt[kind] = now;
				_hbPendingId[kind] = id;
				_hbSealSeen[kind] = false;
			}
			return true;
		}
		via = "送鍵";
		if (!canSendKeys) return false;
		PressTime[key] = now;
		KeyDown(key);
		return true;
	}

	/// <summary>
	/// 熱鍵列觸發後 2 秒內要看到生效：道具＝那一格不再是同一個道具；技能＝遊戲能力狀態變成不可用。
	/// 沒生效就放開冷卻讓它馬上再試；連續 2 次沒生效＝這場那一格改回送鍵（送鍵要前景，背景時這場不再用它）。
	/// 待確認期間身上出現過封印（道具封印或能力封印）＝這次不算失敗。
	/// </summary>
	private static void CheckHotbarEffect(bool direct, long now, bool canSendKeys) {
		for (var kind = 0; kind < 3; kind++) {
			if (_hbPendingAt[kind] == 0) continue;
			// 這一幀讀不到熱鍵列＝判斷不了，作廢這次確認、不算失敗。
			if (!direct) { _hbPendingAt[kind] = 0; continue; }
			var id = _hbPendingId[kind];
			var effective = kind == 0
				? RaceHotbar.ItemSlot < 0 || RaceHotbar.Item != id
				: AbilityActionStatus(id) > 0;
			if (effective) {
				_hbPendingAt[kind] = 0;
				_hbFailures[kind] = 0;
				continue;
			}
			if (now - _hbPendingAt[kind] < 20_000_000L) continue;
			_hbPendingAt[kind] = 0;
			var label = kind == 0 ? "道具" : $"技能 {kind + 1}";
			if (kind == 0) _lastItemUse = 0;
			else {
				_abilityLastPress[kind - 1] = 0;
				_abilityPressed[kind - 1] = false;
				if (kind == 1) LastPress2 = 0;
			}
			if (_hbSealSeen[kind]) {
				Log.Information($"[Hotbar] 直接觸發{label}（{id}）後 2 秒沒生效，但期間身上有道具封印或能力封印，不算失敗");
				continue;
			}
			if (++_hbFailures[kind] < 2) {
				Log.Information($"[Hotbar] 直接觸發{label}（{id}）後 2 秒沒生效，再試一次");
				continue;
			}
			_hbBroken[kind] = true;
			Log.Information($"[Hotbar] 直接觸發{label}（{id}）連續 2 次沒生效，這場{label}改用送鍵{(canSendKeys ? "" : "（遊戲在背景，送鍵要等切回前景）")}");
			if (canSendKeys && !_hbBrokenNoticeShown) {
				_hbBrokenNoticeShown = true;
				ChatGui.Print($"[LatihasChocobo] 直接觸發熱鍵列的{label}沒有生效，這場{label}改用送鍵；送鍵需要遊戲視窗在前景。");
			}
		}
	}

	private static bool HotbarPending() => _hbPendingAt[0] != 0 || _hbPendingAt[1] != 0 || _hbPendingAt[2] != 0;

	// 道具封印與能力封印都讓三種一起不計：實機看過只有能力封印時道具也沒生效（遊戲是否也擋道具未證實），
	// 多放過一次的代價只是晚一點才改送鍵。
	private static void NoteHotbarSeals(RaceStatus status) {
		if ((status & (RaceStatus.ItemSealed | RaceStatus.Silenced)) == 0) return;
		for (var kind = 0; kind < 3; kind++)
			if (_hbPendingAt[kind] != 0) _hbSealSeen[kind] = true;
	}

	// 回 true＝這一幀道具／技能可以直接觸發熱鍵列。函式或模組拿不到＝退回送鍵並提示；格子還沒出現（開場）不提示。
	private static bool ReadHotbar() {
		var st = RaceHotbar.Read();
		if (st == RaceHotbar.ReadStatus.NoFunction) HotbarFallbackNotice("遊戲的熱鍵列觸發函式找不到");
		else if (st == RaceHotbar.ReadStatus.NoModule) HotbarFallbackNotice("讀不到熱鍵列");
		return st == RaceHotbar.ReadStatus.Ok;
	}

	// 熱鍵列讀得到的格位蓋過技能列圖示的辨識（不靠材質，技能 3 也認得出）；讀不到的格照舊用圖示。
	private static void OverlayHotbarSlots() {
		if (RaceHotbar.ItemSlot >= 0) SlotItem = RaceHotbar.Item;
		if (RaceHotbar.Ability2Slot >= 0) SlotAbility2 = RaceHotbar.Ability2;
		if (RaceHotbar.Ability3Slot >= 0) SlotAbility3 = RaceHotbar.Ability3;
	}

	// 「開始」之後第一次退回送鍵時，聊天欄與 log 各說一次（對象、退回成什麼、原因）。
	private static void HotbarFallbackNotice(string reason) {
		if (_hotbarNoticeShown) return;
		_hotbarNoticeShown = true;
		ChatGui.Print($"[LatihasChocobo] 道具／技能沒辦法直接觸發熱鍵列（{reason}），這次改用送鍵；送鍵需要遊戲視窗在前景。");
		Log.Information($"[Hotbar] 直接觸發熱鍵列不可用，改用送鍵：{reason}");
	}

	// 虛擬鍵送不出去就這場改回送鍵（送鍵要前景）：本場呼叫過 HandleInput 後中斷 2 秒，或開跑 30 秒都沒呼叫過。
	// 終點後遊戲本來就不再呼叫，進度 ≥99 不判。
	private static void CheckDirectDriveStall() {
		if (!RaceDirectDrive.Active || RaceProgressPct >= 99 || RaceDirectDrive.CalledWithin(2000)) return;
		if (!RaceDirectDrive.CalledSince(_raceRunningSinceMs) && Environment.TickCount64 - _raceRunningSinceMs < 30_000) return;
		RaceDirectDrive.Stalled = true;
		RaceDirectDrive.ClearKeys();
		Log.Information("[DirectDrive] 比賽中遊戲沒有呼叫賽鳥輸入處理函式，這場加速／轉向改用送鍵（送鍵需要遊戲視窗在前景）");
		if (_directDriveNoticeShown) return;
		_directDriveNoticeShown = true;
		ChatGui.Print("[LatihasChocobo] 加速／轉向直接送指令這場沒有作用，改用送鍵；送鍵需要遊戲視窗在前景。");
	}

	// 設定開著但直送沒就緒：每次「開始」後在比賽中說一次。
	private static void DirectDriveNotice() {
		if (_directDriveNoticeShown) return;
		_directDriveNoticeShown = true;
		var why = RaceDirectDrive.State == RaceDirectDrive.InitState.NotTried ? "還沒掛上，重新勾選設定或重新載入插件" : RaceDirectDrive.StateDetail;
		ChatGui.Print($"[LatihasChocobo] 加速／轉向沒辦法直接送指令（{why}），這次改用送鍵；送鍵需要遊戲視窗在前景。");
		Log.Information($"[DirectDrive] 直送不可用，改用送鍵：{why}");
	}

	private static void LogTactic(string slot, string name, in RaceSituation s, string reason, string via) =>
		Log.Info($"[Tactics] 使用{slot}「{name}」（{via}）：體力 {s.Hp:F0}%、進度 {ProgressText(s.Progress)}（剩餘 {RemainingText(s.Progress)}）、超速 {(s.SpeedHigh ? "是" : "否")}、身上 {(s.StatusKnown ? s.Status.ToString() : "讀不到")}、附近對手 {s.RivalsNear}、前方{(s.RivalAhead ? "有" : "無")}對手、後方{(s.RivalBehindNear ? "有" : "無")}對手、前方道具箱 {(s.CofferAhead ? "有" : "無")}、道具已持有 {s.ItemHeldSeconds:F0} 秒；理由：{reason}");

	private static string ProgressText(float progress) => progress < 0 ? "?" : $"{progress:F0}%";
	private static string RemainingText(float progress) => progress < 0 ? "?" : $"{100f - progress:F0}%";

	/// <summary>配速看時機：回傳這一幀要不要按住加速；體力或進度不知道就回 <paramref name="legacyHold"/>（舊做法）。只在狀態切換時記一行。</summary>
	private static bool TickPace(bool legacyHold, RaceStatus status, float progress) {
		var free = (status & (RaceStatus.Tireless | RaceStatus.SuperSprint)) != 0;
		// 耗量依遊戲實際的加速旗標分類（玩家自己按 W 也算加速）；旗標讀不到、減速中、失控（不管按不按都在加速耗體力）都不取樣。
		var flagKnown = RaceDirectDrive.TryGetInputFlags(out var accelOn, out var braking);
		_drain.Feed(HpPercent, progress, accelOn, free || !flagKnown || braking || (status & RaceStatus.Frenzied) != 0);
		if (flagKnown) {
			_paceFlagFrames++;
			if (accelOn) _paceFlagOn++;
			if (accelOn && !_paceSprinting) _paceManual++;
		}
		var cruise = _drain.Cruise(_lastCruiseDrain);
		var sprint = _drain.Sprint(_lastSprintDrain);
		var d = RaceTactics.DecidePace(HpPercent, progress, status, _paceSprinting, cruise, sprint);
		LastPaceDecision = d;
		LastPaceAt = Environment.TickCount64;
		if (!d.Fallback) RecordPaceCurve(progress, d.Use, free);
		var state = d.Fallback ? 2 : d.Use ? 1 : 0;
		if (state != _paceState) {
			_paceState = state;
			if (d.Fallback)
				Log.Info($"[Tactics] 配速：體力 {(HpPercent < 0 ? "?" : $"{HpPercent:F0}%")}、進度 {ProgressText(progress)} 還沒讀到，暫時照舊做法");
			else
				Log.Info($"[Tactics] 配速：{(d.Use ? "按住加速" : "放開加速")}：體力 {HpPercent:F0}%、進度 {ProgressText(progress)}（剩餘 {RemainingText(progress)}）、身上 {status}、每 1% 路程耗體力 巡航 {cruise:F2}／加速 {sprint:F2}；理由：{d.Reason}");
		}
		if (d.Fallback) return legacyHold;
		_paceSprinting = d.Use;
		return d.Use;
	}

	private static void RecordPaceCurve(float progress, bool hold, bool free) {
		var idx = Math.Clamp((int)(progress / 10f), 0, 10);
		var sec = _raceRunningSinceMs == 0 ? 0f : (Environment.TickCount64 - _raceRunningSinceMs) / 1000f;
		for (var k = 0; k <= idx; k++) {
			if (_curveSec[k] >= 0) continue;
			_curveSec[k] = sec;
			_curveHp[k] = HpPercent;
		}
		var bucket = Math.Min(idx, 9);
		_curveFrames[bucket]++;
		if (hold) _curveHold[bucket]++;
		if (free || CurrentSpeed <= 0f) return;
		var kind = HpPercent <= 0 ? 2 : hold ? 1 : 0;
		_speedSum[kind] += CurrentSpeed;
		_speedN[kind]++;
	}

	// 賽後一行：體力曲線、本場實測耗量、平均速度。量夠的耗量留給下一場當起始值。
	private static void LogPaceSummary() {
		if (_curveSec[0] < 0) return;
		var sb = new System.Text.StringBuilder("[Tactics] 配速紀錄：體力曲線");
		for (var k = 0; k <= 10; k++) {
			if (_curveSec[k] < 0) break;
			sb.Append(' ').Append(k * 10).Append("%:").Append(_curveHp[k].ToString("F0")).Append('(').Append(_curveSec[k].ToString("F0")).Append('s');
			if (k < 10 && _curveFrames[k] > 0) sb.Append("，加速 ").Append(100 * _curveHold[k] / _curveFrames[k]).Append('%');
			sb.Append(')');
		}
		sb.Append($"；實測每 1% 路程耗體力 巡航 {DrainText(_drain.CruiseHp, _drain.CruiseProgress)}、加速 {DrainText(_drain.SprintHp, _drain.SprintProgress)}");
		sb.Append($"；平均速度 巡航 {SpeedText(0)}、加速 {SpeedText(1)}、體力 0 時 {SpeedText(2)} u/s");
		sb.Append(_paceFlagFrames > 0
			? $"；遊戲實際加速 {100 * _paceFlagOn / _paceFlagFrames}%（插件想加速 {100 * _curveHold.Sum() / Math.Max(1, _curveFrames.Sum())}%、玩家自己加速 {_paceManual} 幀）"
			: "；讀不到遊戲加速旗標，耗量沒有取樣");
		_lastCruiseDrain = _drain.Cruise(_lastCruiseDrain);
		_lastSprintDrain = Math.Max(_drain.Sprint(_lastSprintDrain), _lastCruiseDrain + RaceTactics.SprintOverCruiseMin);
		sb.Append($"；下一場起始 巡航 {_lastCruiseDrain:F2}／加速 {_lastSprintDrain:F2}");
		Log.Info(sb.ToString());
	}

	private static string DrainText(float hp, float progress) => progress > 0 ? $"{hp / progress:F2}（樣本 {progress:F0}%）" : "?（沒有樣本）";
	private static string SpeedText(int kind) => _speedN[kind] > 0 ? (_speedSum[kind] / _speedN[kind]).ToString("F1") : "?";

	// 超級衝刺每 1% 路程耗多少體力沒有官方數字：每次結束記一行實測，用來校正 RaceTactics.SuperSprintHpPerProgress。
	private static void TrackSuperSprint(in RaceSituation s) {
		if (!s.StatusKnown) return;
		var on = s.Has(RaceStatus.SuperSprint);
		if (on && _superSprintFromProgress < 0 && s.Progress >= 0) {
			_superSprintFromProgress = s.Progress;
			_superSprintFromHp = s.Hp;
			_superSprintFromMs = Environment.TickCount64;
		} else if (!on && _superSprintFromProgress >= 0) {
			var dist = s.Progress - _superSprintFromProgress;
			Log.Info($"[Tactics] 超級衝刺結束：持續 {(Environment.TickCount64 - _superSprintFromMs) / 1000f:F1} 秒、進度 {_superSprintFromProgress:F0}%→{ProgressText(s.Progress)}、體力 {_superSprintFromHp:F1}%→{s.Hp:F1}%（每 1% 路程約耗體力 {(dist > 0 ? $"{(_superSprintFromHp - s.Hp) / dist:F1}" : "?")}）");
			_superSprintFromProgress = -1;
		}
	}

	// 診斷用：寵物熱鍵列（比賽中＝賽鳥技能列）前 4 格的種類與編號，只在每場一次的技能列 log 呼叫。
	private static unsafe string PetHotbarSummary() {
		try {
			var hb = RaptureHotbarModule.Instance();
			if (hb == null) return "讀不到";
			var sb = new System.Text.StringBuilder();
			for (var i = 0; i < 4; i++) {
				ref var slot = ref hb->PetHotbar.Slots[i];
				sb.Append(i == 0 ? "" : "、").Append((int)slot.CommandType).Append(':').Append(slot.CommandId);
			}
			return sb.ToString();
		} catch (InvalidOperationException) {
			return "讀不到";
		}
	}

	private static string ItemName(int id) {
		var name = DataManager.GetExcelSheet<Lumina.Excel.Sheets.ChocoboRaceItem>().GetRowOrDefault((uint)id)?.Name.ExtractText();
		return string.IsNullOrEmpty(name) ? $"#{id}" : name;
	}

	private static string AbilityLabel(int id) {
		if (id <= 0) return "認不出";
		var name = DataManager.GetExcelSheet<Lumina.Excel.Sheets.ChocoboRaceAbility>().GetRowOrDefault((uint)id)?.Name.ExtractText();
		return $"{(string.IsNullOrEmpty(name) ? $"#{id}" : name)}（{(RaceTactics.IsActiveAbility(id) ? "主動" : "被動")}）";
	}

	// 熱鍵列讀得到、只有一個賽鳥技能格＝這隻陸行鳥只有一個主動能力（另一個是被動，不上熱鍵列），不是認不出。
	private static string Skill3Label(bool direct) =>
		SlotAbility3 > 0 ? AbilityLabel(SlotAbility3)
		: direct && RaceHotbar.Ability2Slot >= 0 && RaceHotbar.Ability3Slot < 0 ? "沒有（熱鍵列只有一個賽鳥技能）"
		: "認不出";

	// 診斷用（每場一次）：能力值與先天／後天能力，給離線調配速係數對照。
	private static unsafe string ChocoboSummary() {
		if (!RaceChocoboManagerAvailable) return "讀不到";
		var m = RaceChocoboManager.Instance();
		if (m == null) return "讀不到";
		return $"最高速度 {m->MaximumSpeed}、加速力 {m->Acceleration}、體力 {m->Endurance}、持久力 {m->Stamina}、適應力 {m->Cunning}；先天性能力 {AbilityLabel(m->AbilityHereditary)}、後天性能力 {AbilityLabel(m->AbilityLearned)}";
	}

	private static void ResetTactics() {
		_heldItemId = 0;
		_heldItemSince = 0;
		Array.Clear(_abilityLastPress);
		Array.Clear(_abilityPressed);
		_actionStatusEverReady = _actionStatusDistrust = false;
		_slotLayoutLogged = false;
		Array.Clear(_hbPendingAt);
		Array.Clear(_hbFailures);
		Array.Clear(_hbBroken);
		Array.Clear(_hbSealSeen);
		_hbBrokenNoticeShown = false;
		_raceStatusSeen = _raceStatusPrev = RaceStatus.None;
		HpPercent = -1;
		RaceProgressPct = -1;
		RaceRemainingPct = 100;
		_paceSprinting = false;
		_paceState = -1;
		_superSprintFromProgress = -1;
		_drain = default;
		_paceFlagFrames = _paceFlagOn = _paceManual = 0;
		Array.Fill(_curveSec, -1f);
		Array.Clear(_curveHold);
		Array.Clear(_curveFrames);
		Array.Clear(_speedSum);
		Array.Clear(_speedN);
		RaceDirectDrive.Stalled = false;
		Array.Clear(_raceJumps);
		Array.Clear(_raceJumpsLifted);
		LastSituationAt = LastPaceAt = 0;
	}

	private static void LogJumpSummary() {
		if (_raceJumps[0] + _raceJumps[1] == 0) return;
		Log.Information($"[Jump] 本場跳躍：直送 {_raceJumps[0]} 次（離地 {_raceJumpsLifted[0]}）、送鍵 {_raceJumps[1]} 次（離地 {_raceJumpsLifted[1]}）；校正 {Configuration.JumpPeakTime:F2} 秒／{Configuration.JumpPeakHeight:F1}");
	}

	/// <summary>
	/// 點擊按鈕元件（複用按鈕自身既有的事件）。任何一層取不到就當「這次按不動」直接返回。
	/// <para>🔴 <c>AtkComponentBase</c> 有<b>兩個</b>指標欄位：<c>+0xA0</c> 的 <c>AtkResNode</c> 與
	/// <c>+0xA8</c> 的 <c>OwnerNode</c>，而 CS 的 <c>IsEnabled</c> 解的是<b>後者</b>
	/// （<c>OwnerNode-&gt;AtkResNode.NodeFlags.HasFlag(...)</c>）且對它零 null 檢查。
	/// 所以「先驗 AtkResNode 再讀 IsEnabled」擋不到東西，必須在讀 <c>IsEnabled</c> 之前
	/// 就把 <c>OwnerNode</c> 驗掉。AVE 是 .NET Core 的 corrupted-state exception，
	/// 呼叫端那圈 <c>try/catch</c> 完全攔不到。</para>
	/// </summary>
	private static unsafe void Click(AtkComponentButton* target, AtkUnitBase* addon, string addonName) {
		if (target == null) return;

		var owner = target->AtkComponentBase.OwnerNode;
		if (owner == null) return;

		var res = target->AtkComponentBase.AtkResNode;
		if (res == null) return;

		if (!target->IsEnabled || !res->IsVisible()) return;

		var btnRes = owner->AtkResNode;
		var evt = btnRes.AtkEventManager.Event;
		if (evt == null) return;

		// 🔴🔴 這行以下就是「對正在關閉中的窗送事件 = 原生 AccessViolation」的地方,
		// 而 AVE 是 corrupted-state exception, 呼叫端那圈 try/catch 完全攔不到 —— 唯一的防護是不要送第二次。
		// 守衛放在所有「按不按得動」的檢查之後、緊接著送出之前: 它一回 true 就已經把「按過了」記下去,
		// 登記完卻不按會白白封鎖到逃生口為止。
		if (!AddonPressGuard.TryBeginPress(addonName, (nint)addon)) return;

		// 🔴 只送一次，也不碰 StateFlags：同一次呼叫內送兩次的話，第一次若讓視窗開始關閉，第二次就落在關閉幀上
		// （幀級守衛切不開同一次呼叫內的兩次送出）。ReceiveEvent 是直接呼叫虛擬函式、不經事件派送，清 StateFlags
		// 對這次送出沒有作用；反而 StateFlags 存著必須留著的持久位元（Pooled／IsGlobalEvent），清成 None 會讓事件池
		// 配出來的區塊被丟進一般堆的 free() —— 延遲發作的堆積損毀。ECommons ClickHelper 對同樣的形狀也是只送一次。
		addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt);
	}

	private static unsafe bool ClickContentsFinderJoin() {
		var cfPtr = GameGui.GetAddonByName("ContentsFinder", 1).Address;
		if (cfPtr == nint.Zero) return false;
		var cf = (AtkUnitBase*)cfPtr;
		if (!cf->IsVisible) return false;
		try {
			foreach (var nodeWrapper in AllAtkUnitBaseByType(cf, 1001)) {
				var node = nodeWrapper.Node;
				// 元件還沒建好時 GetAsAtkComponentButton 會回 null；IsEnabled 解的是 OwnerNode，兩個都要先驗。
				var btn = node->GetAsAtkComponentButton();
				if (btn == null || btn->AtkComponentBase.OwnerNode == null) continue;
				if (!btn->IsEnabled || !node->IsVisible()) continue;
				// 直接用上面已經驗過非 null 的 btn，不再呼叫一次 GetComponent()——
				// 那是另一個原生呼叫，回 null 時 ->UldManager 又是一個存取違規入口。
				// GetAsAtkTextNode() 同樣是原生呼叫且會回 null，所以走 TextOfNode 逐層驗。
				var text = TextOfNode(FindFirstNodeByType(btn->AtkComponentBase.UldManager, (int)NodeType.Text));
				if (!text.Contains("參加") && !text.Contains("参加") && !text.Contains("Join")) continue;
				Click(btn, cf, "ContentsFinder");
				Log.Info("[RequestRace] 點擊 ContentsFinder 參加按鈕");
				return true;
			}
		} catch (Exception ex) {
			Log.Warning($"[RequestRace] ContentsFinder 按鈕點擊失敗: {ex.Message}");
		}
		return false;
	}

	private static unsafe void OpenContentsFinder() {
		try {
			// 🔴 兩層都會回 null：AgentModule.Instance() 在 UIModule 還沒建好（登入畫面、跳圖載入中）時回 null，
			// GetAgentByInternalId 在該 agent 還沒建立時也回 null；對 null 做原生呼叫是 try/catch 攔不到的存取違規。
			// 這裡特別容易踩到：TerritoryChanged 會在延遲數秒後呼叫 RequestRace()，那個時間點可能還在載入畫面。
			// 取不到就當「這次開不起來」靜默返回 —— RequestRace() 後面本來就有一次延遲重試的點擊。
			var agentModule = AgentModule.Instance();
			if (agentModule == null) return;
			var agent = agentModule->GetAgentByInternalId(AgentId.ContentsFinder);
			if (agent == null) return;
			agent->Show();
		} catch (Exception ex) {
			Log.Warning($"[RequestRace] 開啟義務搜尋器失敗: {ex.Message}");
		}
	}

	internal static void RequestRace() {
		if (ClickContentsFinderJoin()) return;
		OpenContentsFinder();
		// 🔴 刻意用**帶延遲的** RunOnTick，不用 Task.Run＋RunOnFrameworkThread：後者在 Framework.IsFrameworkUnloading
		//    為真時**不排隊，而是就地在呼叫端的執行緒上執行** ⇒ 關遊戲那三秒內 ClickContentsFinderJoin() 會在執行緒池上
		//    解參考 addon 指標，是 try/catch 攔不到的存取違規。本 pin 的 RunOnTick 在卸載期且 delay 不為 default 時
		//    回的是 Task.FromCanceled，委派根本不會執行。
		var ticket = DelayTicket.Current;
		_ = Framework.RunOnTick(() => {
			if (DelayTicket.IsCurrent(ticket) && Configuration.Enabled && SessionActive && !StopLatched && !ClickContentsFinderJoin())
				Log.Info("[RequestRace] 3 秒後補按仍找不到義務搜尋器的「參加」按鈕，自動循環可能停在這裡（沒在排隊的話請手動按參加）");
		}, TimeSpan.FromSeconds(3));
	}

	private static void ShowManualStartNotice() {
		_manualStartNoticePending = false;
		Configuration.ManualStartNoticeShown = true;
		Configuration.Save();
		ChatGui.Print("[LatihasChocobo] 自動循環改成每次要按「開始」：載入插件、進賽道、登入都不會再自動開始，請在主介面（/lc）按「開始」。");
		Log.Info("[Session] 已提示：自動循環改成每次要按「開始」");
	}

	private static void Notify() {
		unsafe { FFXIVClientStructs.FFXIV.Client.UI.UIGlobals.PlaySoundEffect(36); }
	}

	// CS 的 Instance() 位址解不出時會擲例外，先看產生的位址指標。
	internal static unsafe bool RaceChocoboManagerAvailable => RaceChocoboManager.StaticAddressPointers.pInstance != null;

	private static unsafe void CheckRankUp() {
		if (!RaceChocoboManagerAvailable) return;
		var mgr = RaceChocoboManager.Instance();
		var rank = mgr->Rank;
		if (_lastRank != 0 && rank == 40 && _lastRank == 39 && Configuration.AutoDuty) {
			Configuration.AutoDuty = false;
			Configuration.Save();
			isRunning = false;
			ChatGui.Print("[LatihasChocobo] 已達40級，自動循環已停止。");
			Notify();
			Log.Info("[RankUp] 競賽等級升至40，AutoDuty 已關閉");
		}
		_lastRank = rank;
	}

	/// <summary>
	/// 從 <c>_RaceChocoboParameter</c> 讀「加速狀態」與「體力百分比」。
	/// <para>🔴 每幀路徑。addon 在賽前／賽後／載入中都不存在，所以「取不到」是常態不是異常：
	/// 一律靜默返回（<see cref="speedHigh"/> 維持 false、<see cref="HpPercent"/> 沿用前值），
	/// **不記錄** —— 這裡記一行就是每幀洗版。</para>
	/// <para>🔴 <c>NodeList</c> 是原生指標陣列，只判空是半套：<c>NodeListCount</c> 為 0 時
	/// <c>[Count - 1]</c> 是**索引 -1**，讀到的是陣列前方的堆積垃圾（不是 null），
	/// 拿去呼叫 <c>GetAsAtkImageNode()</c>（<c>[MemberFunction]</c> 原生呼叫）就是攔不到的存取違規。
	/// 所以要①容器判空②上界／下界檢查③取出的節點再判空。</para>
	/// </summary>
	private static unsafe void UpdateRaceParameter() {
		var ptr = GameGui.GetAddonByName("_RaceChocoboParameter", 1).Address;
		if (ptr == IntPtr.Zero) return;
		var addon = (AtkUnitBase*)ptr;

		var uld = addon->UldManager;
		if (uld.NodeList != null && uld.NodeListCount > 0) {
			var lastNode = uld.NodeList[uld.NodeListCount - 1];
			if (lastNode != null) {
				var speedNode = lastNode->GetAsAtkImageNode();
				// IsVisible() 也是 [MemberFunction]，一樣要在節點確定非 null 之後才叫。
				if (speedNode != null && speedNode->IsVisible()) {
					if (TryTextureFileName(TextureOfImageNode(speedNode), out var fileName)) speedHigh = fileName.IndexOf("180043"u8) >= 0;
				}
			}
		}

		var counterNode = FindFirstNodeByType(addon->UldManager, (int)NodeType.Counter);
		if (counterNode == null) return;
		var counter = counterNode->GetAsAtkCounterNode();
		if (counter == null) return;
		// 解碼到堆疊上的緩衝區（與 NodeText.ToString() 逐字相同），每幀不配置字串。
		var hpText = RaceTactics.DecodeUtf8(counter->NodeText.AsSpan(), stackalloc char[64]);
		// 用 TryParse：文字還沒填好時沿用前值，不會每幀丟例外＋記一行警告。
		if (hpText.Length >= 2 && float.TryParse(hpText[..^1], out var hp)) HpPercent = hp;
	}

	/// <summary>
	/// 從 <c>_ToDoList</c> 讀已跑的路程百分比。🔴 每幀路徑，取不到就沿用本場前一次讀到的值；
	/// 進賽道時重設成「不知道」，本場第一筆若像舊畫面殘留就不收（<see cref="RaceTactics.AcceptProgressReading"/>）。
	/// </summary>
	private static unsafe void UpdateRacePercent() {
		var found = false;
		var _ToDoList = (AtkUnitBase*)GameGui.GetAddonByName("_ToDoList", 1).Address;
		if (_ToDoList == null || _ToDoList->UldManager.NodeList == null) return;
		// 與 AllAtkUnitBaseByType＋TextOfNode 同一條走訪與判空，但不建清單、文字解碼到堆疊緩衝區；
		// StartsWith 照舊用目前文化（string.StartsWith(string) 的語意）。
		Span<char> buf = stackalloc char[256];
		var uld = _ToDoList->UldManager;
		for (var i = 0; i < uld.NodeListCount; i++) {
			var BaseComponentNode = uld.NodeList[i];
			if (BaseComponentNode == null || (int)BaseComponentNode->Type != 1008) continue;
			// GetComponent() 回 null 時 ->UldManager 是存取違規入口（見 ComponentOf 的說明）。
			var component = ComponentOf(BaseComponentNode);
			if (component == null) continue;
			var cu = component->UldManager;
			if (cu.NodeList == null) continue;
			for (var j = 0; j < cu.NodeListCount; j++) {
				var NodeText = cu.NodeList[j];
				if (NodeText == null || (int)NodeText->Type != (int)NodeType.Text) continue;
				var textNode = NodeText->GetAsAtkTextNode();
				var str = textNode == null ? ReadOnlySpan<char>.Empty : RaceTactics.DecodeUtf8(textNode->NodeText.AsSpan(), buf);
				if (!str.StartsWith("進度：", StringComparison.CurrentCulture)) continue;
				if (RaceTactics.ParseTodoProgress(str, out var pct)
				    && RaceTactics.AcceptProgressReading(pct, RaceProgressPct < 0, (NowTicks() - _raceEnteredTicks) / 10_000_000f)) {
					RaceProgressPct = pct;
					RaceRemainingPct = 100 - pct;
				}
				found = true;
				break;
			}
			if (found) break;
		}
	}

	// 送鍵要遊戲視窗在前景（否則 SendMessage 可能被忽略）。每場比賽只在第一次需要時拉回前景一次；
	// 之後使用者自己切走就讓位：放開按著的鍵、暫停送鍵，切回來自動接續，不再每幀搶焦點。
	private static bool TickForeground() {
		if (mwh == IntPtr.Zero || GetForegroundWindow() == mwh) {
			_raceForegroundClaimed = true;
			if (_foregroundYieldLogged) {
				_foregroundYieldLogged = false;
				Log.Info("[Foreground] 遊戲視窗回到前景，繼續自動賽鳥送鍵");
			}
			return true;
		}
		if (!_raceForegroundClaimed) {
			_raceForegroundClaimed = true;
			SetForegroundWindow(mwh);
			Log.Info("[Foreground] 比賽開始時遊戲視窗不在前景，拉回前景一次");
			return false;
		}
		if (!_foregroundYieldLogged) {
			_foregroundYieldLogged = true;
			Log.Info("[Foreground] 遊戲視窗不在前景（你切到別的視窗），暫停自動賽鳥送鍵；切回遊戲後自動繼續");
		}
		return false;
	}

	// YesAlready 的「賽鳥結果」功能在結果窗 PostSetup 當下就按；比賽中持續請它暫停，
	// 結果窗出現前已確定它不會按，插件才按（見 ResultClaimCoversWindow）。只在主執行緒呼叫。
	private static void TickResultClaim() {
		var now = Environment.TickCount64;
		var absenceBroken = _resultClaimByAbsence && _resultClaimUntil > now && IsYesAlreadyPresent();
		if (!absenceBroken && _lastResultClaimAttempt != 0 && now - _lastResultClaimAttempt < ResultClaimRenewMs) return;
		_lastResultClaimAttempt = now;
		var claim = TryPauseYesAlreadyResult();
		if (claim == ResultClaim.Failed) {
			_resultClaimUntil = 0;
			_resultClaimByAbsence = false;
			if (!_resultClaimFailLogged) {
				_resultClaimFailLogged = true;
				Log.Info("[RaceChocoboResult] 無法確認 YesAlready 不會按賽鳥結果窗，這場的結果窗交給它或你自己按");
			}
			return;
		}
		// 從「不在」轉成真的暫停：在那之前已出現的結果窗可能已被它在 PostSetup 按過，起點重算。
		if (_resultClaimUntil <= now || (_resultClaimByAbsence && claim == ResultClaim.Paused)) _resultClaimFromSeq = _pressSeq;
		_resultClaimByAbsence = claim == ResultClaim.YesAlreadyAbsent;
		_resultClaimUntil = now + ResultClaimMs;
	}

	// Paused／YesAlreadyAbsent＝確定 YesAlready 這段時間不會按（已暫停、那個功能找不到或沒啟用、或它根本沒載入）。
	private static ResultClaim TryPauseYesAlreadyResult() {
		try {
			_yesAlreadyPauseBother ??= PluginInterface.GetIpcSubscriber<string, int, bool>(YesAlreadyPauseBotherIpc);
			_yesAlreadyPauseBother.InvokeFunc(YesAlreadyResultFeature, ResultClaimMs);
			return ResultClaim.Paused;
		} catch (IpcNotReadyError) {
			// 沒載入＝不會按；載入了卻沒有這個端點＝版本不明，不能假設它不會按。
			return IsYesAlreadyLoaded() ? ResultClaim.Failed : ResultClaim.YesAlreadyAbsent;
		} catch (Exception e) {
			Log.Info(e, "[RaceChocoboResult] 呼叫 YesAlready.PauseBother 失敗");
			return ResultClaim.Failed;
		}
	}

	// 端點在 YesAlready 建構子裡比監聽器先註冊 ⇒ HasFunction 涵蓋「載入中、IsLoaded 還沒轉 true」那段。每幀呼叫，要便宜。
	private static bool IsYesAlreadyPresent() => _yesAlreadyPauseBother?.HasFunction == true || IsYesAlreadyLoaded();

	// 清單參照沒變就沿用上次找到的包裝、只讀即時的 IsLoaded；清單一變（安裝、更新換實例）就重找。只在主執行緒呼叫。
	private static bool IsYesAlreadyLoaded() {
		var list = PluginInterface.InstalledPlugins;
		if (!ReferenceEquals(list, _yesAlreadyListSnapshot)) {
			_yesAlreadyListSnapshot = list;
			_yesAlreadyEntries = list.Where(static p => p.InternalName == "YesAlready").ToArray();
		}
		foreach (var p in _yesAlreadyEntries)
			if (p.IsLoaded) return true;
		return false;
	}

	// 結果窗第一次被看到之前，暫停就已經生效而且現在還有效。
	private static bool ResultClaimCoversWindow() {
		if (_resultFirstSeenSeq == 0) _resultFirstSeenSeq = _pressSeq;
		return _resultClaimUntil > Environment.TickCount64 && _resultClaimFromSeq < _resultFirstSeenSeq;
	}

	private static void ResetResultClaim() {
		_lastResultClaimAttempt = 0;
		_resultClaimFromSeq = 0;
		_resultClaimUntil = 0;
		_resultFirstSeenSeq = 0;
		_resultClaimByAbsence = false;
		_resultClaimFailLogged = false;
	}

	private static unsafe void Press(IFramework framework) {
		_pressSeq++;
		RaceDirectDrive.Tick();
		var externalStop = Interlocked.Exchange(ref _pendingExternalStop, null);
		if (externalStop != null) StopAll(externalStop);
		if (_manualStartNoticePending && ClientState.IsLoggedIn) ShowManualStartNotice();
		if (Configuration.Enabled) CheckRankUp();
		// 結果視窗每場抄一次、只讀不按，不論有沒有在自動操作（手動跑的場次也記進戰績）。
		if (_resultDump == null && InRace()) CaptureResultWindow();
		// 賽道外一律不送按鍵，不只靠 isRunning 有沒有被及時清掉。
		if (!Configuration.Enabled || !SessionActive || !isRunning || !InRace()) {
			// 不再操作時把還按著的鍵放開（取消啟用、升到 40 級自動停止、離開賽道）。
			ReleaseHeldKeys();
			_raceForegroundClaimed = false;
			_foregroundYieldLogged = false;
			_raceRunningSinceMs = 0;
			ResetResultClaim();
			return;
		}
		if (_raceRunningSinceMs == 0) _raceRunningSinceMs = Environment.TickCount64;
		CheckDirectDriveStall();
		// 直送移動時不搶前景：前景讓位只管送鍵路徑。
		var moveDirect = RaceDirectDrive.Active;
		var canSendKeys = moveDirect ? mwh == IntPtr.Zero || GetForegroundWindow() == mwh : TickForeground();
		if (Configuration.DirectMovement && !moveDirect) DirectDriveNotice();
		TickResultClaim();
		var direct = Configuration.DirectHotbar && ReadHotbar();
		CheckHotbarEffect(direct, NowTicks(), canSendKeys);
		// Item — check first for fastest response
		canUseItem = CanUseItem();
		var smart = Configuration.SmartItemSkill;
		if (smart) {
			ReadRaceSlots();
			if (direct) OverlayHotbarSlots();
		}
		// 看時機模式只接手認得出來的道具格；認不出就照舊做法。
		var smartItem = smart && SlotItem >= 0;
		var legacyItemIndex = direct && RaceHotbar.Item > 0 ? RaceHotbar.ItemSlot : -1;
		if (!smartItem && Configuration.AutoUseItem && (canUseItem || legacyItemIndex >= 0) && NowTicks() - _lastItemUse > 100_000_000L) {
			var itemNow = NowTicks();
			// 送鍵時用 PressTime 機制持按 PRESS_TIME ms 後才放開，避免 0ms 按鍵被遊戲忽略
			if (UseRaceSlot(Configuration.KC_1, 0, legacyItemIndex, HotbarSlotType.ChocoboRaceItem, RaceHotbar.Item, canSendKeys, itemNow, out _))
				_lastItemUse = itemNow;
		}
		// End
		try {
			var ptr = GameGui.GetAddonByName("RaceChocoboResult", 1).Address;
			if (ptr == IntPtr.Zero) {
				_resultFirstSeenSeq = 0;
			} else if (ResultClaimCoversWindow()) {
				var RaceChocoboResult = (AtkUnitBase*)ptr;
				// 節點找不到時 FirstAtkUnitBaseByType 丟一般例外（外面這圈接得到），不會回 null。
				var resultNode = FirstAtkUnitBaseByType(RaceChocoboResult->UldManager, 1001);
				Click(resultNode->GetAsAtkComponentButton(), RaceChocoboResult, "RaceChocoboResult");
			}
		} catch (Exception) {
			//ignored
		}
		// Race
		speedHigh = false;
		try {
			UpdateRaceParameter();
		} catch (Exception e) {
			LogThrottled("UpdateRaceParameter", e);
		}
		try {
			UpdateRacePercent();
		} catch (Exception e) {
			LogThrottled("UpdateRacePercent", e);
		}
		if (!canSendKeys) {
			ReleaseSentKeys();
			// 道具／技能能直接觸發熱鍵列時不需要前景：只略過下面的移動送鍵。
			if (!direct && !moveDirect) return;
		}
		// 用靜止物件計算速度
		var nowTicks = NowTicks();
		// 技能2：體力充足(>70%)或進度>75%時使用，最短冷卻20秒
		var skill2Cooldown = nowTicks - LastPress2 > 200_000_000L;
		// 🔴 載入畫面／登出的瞬間 LocalPlayer 會是 null，而 isRunning 這時仍可能是 true
		// （TerritoryChanged 是延遲 AutoDutyWait 秒才設 true 的）。NRE 竄出 Framework.Update 會每幀記一行 error，
		// 而且這行之後的整段（速度計算、跳躍錄製、物件掃描、轉向）每幀都不執行。取不到玩家就跳過這一幀；
		// 按鍵不會卡住 —— 離開賽道時 TerritoryChanged 已經負責放開 PressTime 裡的所有鍵。
		var player = ObjectTable.LocalPlayer;
		if (player == null) return;
		if (moveDirect) RaceDirectDrive.Feed(((CSCharacter*)player.Address)->Mode == CharacterModes.RaceChocobo);
		// 進度只用遊戲任務清單的值：賽道記憶的路徑常是半段（排序斷掉），會把中段算成終點。
		var progressPct = RaceProgressPct;
		var useSkill2 = skill2Cooldown && (HpPercent > 70 || progressPct > 75) && progressPct > 5;
		var status = RaceStatus.None;
		var statusKnown = false;
		if (smart || Configuration.SmartPacing || HotbarPending()) status = ReadRaceStatus(player, out statusKnown);
		if (statusKnown) NoteHotbarSeals(status);
		if (smart) useSkill2 = TickTactics(player, progressPct, status, statusKnown, nowTicks, smartItem, useSkill2, direct, canSendKeys);
		// 不走 TryPress：它對第一次用到的鍵只登記時間、下一幀才按，而這裡有 20 秒冷卻、沒有下一幀。
		if (useSkill2 && UseRaceSlot(Configuration.KC_2, 1, direct ? RaceHotbar.Ability2Slot : -1, HotbarSlotType.ChocoboRaceAbility, RaceHotbar.Ability2, canSendKeys, nowTicks, out _))
			LastPress2 = nowTicks;
		if (!canSendKeys && !moveDirect) return;
		L = Configuration.DisableSpeedUpWhenLowHP && HpPercent < RaceRemainingPct;
		H = Configuration.EnableSpeedUpWhenHighHP && HpPercent - RaceRemainingPct >= 5;
		var notSpeedHigh = !speedHigh || _random.NextDouble() * 100 < Configuration.SpeedHighW && !L || H;
		if (Configuration.SmartPacing) notSpeedHigh = TickPace(notSpeedHigh, status, progressPct);
		// 不用 LINQ：捕獲 nowTicks 的 lambda 會讓編譯器在方法開頭就配置閉包，沒在比賽的每一幀也付。
		foreach (var (code, pressedAt) in PressTime) {
			if (nowTicks - pressedAt <= PRESS_TIME) continue;
			if (notSpeedHigh && code == Configuration.KC_W) continue;
			// 送鍵路徑：W 不是插件按著的就不送放開（每幀送放開會把玩家自己按著的 W 蓋掉）；直送路徑的放開只清虛擬鍵。
			if (code == Configuration.KC_W && !HeldKeys.IsDown(code) && !RaceDirectDrive.Active) continue;
			if (!canSendKeys && !RaceDirectDrive.IsMoveKey(code)) continue;
			KeyUp(code);
		}
		if (notSpeedHigh) TryPress(Configuration.KC_W);
		// 速度計算（player 已在上面驗過非 null）
		_speedMeter.Sample(player.Position, nowTicks);
		CurrentSpeed = _speedMeter.Speed;

		// 跳躍弧線錄製：追蹤按下 SPACE 後的 Y 軌跡（判定規則見 JumpArc），只拿真的跳起來的弧線校正最高點時間與高度。
		if (_jumpRecording && _jumpArc.Update(nowTicks, player.Position.Y) != JumpArc.Outcome.Pending) FinishJumpRecord();
		_jumpGate.Update(nowTicks, player.Position.Y);
		if (_jumpCostUntil != 0) TickJumpCost(player, nowTicks);

		var playerPos = player.Position;
		var playerRot = player.Rotation;
		var badDir = Direction.InValid;
		uint badId = 0;
		Vector3 badPos = default;
		float badFwd = 0, badLat = 0, badClear = 0;
		uint badEnt = 0;
		var badDist = float.MaxValue;
		var guardSide = 0;
		var guardFwd = float.MaxValue;
		_trapBuf.Clear();
		_goodBuf.Clear();
		_rowN = 0;
		foreach (var obj in ObjectTable) {
			if (obj.ObjectKind != ObjectKind.EventObj && obj.ObjectKind != ObjectKind.BattleNpc) continue;
			var baseId = obj.BaseId;
			if (BadObjectType.ContainsKey(baseId)) {
				var pos = obj.Position;
				TrackMemory.RecordObject(baseId, pos);
				var clear = RaceAvoid.Clearance(baseId);
				_trapBuf.Add((pos.X, pos.Z, clear));
				var side = EvalSide(playerPos, playerRot, baseId, pos, out var f, out var l);
				if (RaceAvoid.IsGroundTrap(baseId) && f > 0 && pos.Y - playerPos.Y >= -4 && _rowN < RaceAvoid.MaxRowTraps) {
					_rowSeen[_rowN] = new RaceAvoid.TrapSeen(f, l, clear);
					_rowIds[_rowN] = baseId;
					_rowPos[_rowN++] = pos;
				}
				var d = Vector3.Distance(playerPos, pos);
				// 只有實際會產生有效閃避方向的壞物件才搶佔優先權
				if (d < badDist && side != Direction.InValid) { badDir = side; badId = baseId; badPos = pos; badFwd = f; badLat = l; badClear = clear; badDist = d; badEnt = obj.EntityId; }
				// 擋路或剛閃開還在旁邊的最近陷阱：路線不可把車拉回它那一側。
				if (f > 0 && f < RaceAvoid.TriggerMax && MathF.Abs(l) < clear + RaceAvoid.ExitMargin && f < guardFwd) { guardSide = l >= 0 ? 1 : -1; guardFwd = f; }
			} else if (GoodObjectType.ContainsKey(baseId)) {
				var pos = obj.Position;
				TrackMemory.RecordObject(baseId, pos);
				if (_goodBuf.Count < 32 && RaceAvoid.WantsDetour(baseId, _heldItemId)) _goodBuf.Add((baseId, pos));
			}
		}
		TrackMemory.RecordWaypoint(playerPos, playerRot);
		foreach (var obj in ObjectTable) {
			if (obj.ObjectKind != ObjectKind.BattleNpc || obj.BaseId != 3705) continue;
			if (Vector3.Distance(playerPos, obj.Position) < 150f)
				TrackMemory.RecordOpponentWaypoint(obj.Position, obj.Rotation);
		}
		// 好物件：取「前方、改得來、去的路上沒有陷阱」中最近的（舊版取最近的一個，落在背後的箱子會擋住前面的）；
		// 已鎖定的目標還有效就一直選它，通過或放棄才換。
		var goodDir = Direction.InValid;
		uint goodId = 0;
		Vector3 goodPos = default;
		float goodFwd = 0, goodLat = 0;
		var goodDist = float.MaxValue;
		var goodKey = -1L;
		foreach (var (gid, gpos) in _goodBuf) {
			var side = EvalSide(playerPos, playerRot, gid, gpos, out var f, out var l);
			if (side == Direction.InValid) continue;
			if (TrapNearPath(playerPos, gpos)) { LogAvoid(gid, gpos, 2, f, l, "陷阱在去撿的路上"); continue; }
			var key = TrapKey(gid, gpos);
			var d = key == _pickLockKey ? -1f : Vector3.Distance(playerPos, gpos);
			if (d < goodDist) { goodDir = side; goodId = gid; goodPos = gpos; goodFwd = f; goodLat = l; goodDist = d; goodKey = key; }
		}
		// 轉向中剛進入直走：放開轉向鍵，不讓按住時間把車頭帶過頭。
		var enterHold = goodDir == Direction.Front && goodKey == _pickLockKey && !_pickLockHold;
		_pickLockKey = goodKey;
		_pickLockHold = goodDir == Direction.Front;
		_route.UpdateTracking(playerPos, progressPct);
		var plan = PlanTraps(playerPos, playerRot, nowTicks, out var ti);
		if (plan == TrapPlan.Jump) {
			badDir = Direction.FrontUp;
			badId = _rowIds[ti];
			badPos = _rowPos[ti];
			badFwd = _rowSeen[ti].Fwd;
			badLat = _rowSeen[ti].Lat;
			badClear = _rowSeen[ti].R;
			badEnt = 0;
		} else if (plan != TrapPlan.None) {
			badDir = goodDir = Direction.InValid;
		}
		var isBad = badDir != Direction.InValid;
		var dir = isBad ? badDir : goodDir;
		if (isBad && badDir is Direction.Left or Direction.Right) {
			_trapLatchKey = TrapKey(badId, badPos);
			_trapLatchSide = badDir;
			_trapLatchTicks = nowTicks;
		}
		if (isBad) LogAvoid(badId, badPos, 0, badFwd, badLat, badDir == Direction.FrontUp ? "起跳" : badDir == Direction.Right ? "往左閃" : "往右閃", badClear, badEnt);
		else if (dir != Direction.InValid) LogAvoid(goodId, goodPos, 1, goodFwd, goodLat, dir == Direction.FrontUp ? "起跳" : dir == Direction.Front ? "直走" : dir == Direction.Right ? "往右" : "往左");
		if (_jumpDeferKey != -1 && !(dir == Direction.FrontUp && TrapKey(isBad ? badId : goodId, isBad ? badPos : goodPos) == _jumpDeferKey))
			DropJumpDefer(nowTicks, "物件已不在起跳範圍（通過、改閃或換了別的物件）");
		// 全寬排：起跳距離外不轉向（不鑽空隙）；連續段：貼邊界（預設左）。
		if (plan == TrapPlan.Hold) goto endPress;
		if (plan is TrapPlan.EdgeLeft or TrapPlan.EdgeRight) {
			var toward = plan == TrapPlan.EdgeLeft ? Configuration.KC_A : Configuration.KC_D;
			KeyUp(plan == TrapPlan.EdgeLeft ? Configuration.KC_D : Configuration.KC_A);
			TryPress(toward);
			goto endPress;
		}
		switch (dir) {
			case Direction.Left:
				KeyUp(isBad ? Configuration.KC_A : Configuration.KC_D);
				TryPress(isBad ? Configuration.KC_D : Configuration.KC_A);
				break;
			case Direction.Right:
				KeyUp(isBad ? Configuration.KC_D : Configuration.KC_A);
				TryPress(isBad ? Configuration.KC_A : Configuration.KC_D);
				break;
			case Direction.FrontUp: {
				// 起跳條件看「上一跳落地了沒」與物件，不看 PressTime 有沒有 SPACE（PressTime 永不清除）。
				var jumpId = isBad ? badId : goodId;
				var jumpPos = isBad ? badPos : goodPos;
				var jumpKey = TrapKey(jumpId, jumpPos);
				if (jumpKey == _jumpKey) break;
				// 弧線還在錄不代表不能跳：只有起跳後 JumpRearmTicks 內（多半還在空中）擋；之後的新跳把舊紀錄結束掉。
				if (_jumpRecording && nowTicks - _jumpStartTicks < JumpRearmTicks) break;
				// 直送不可用時跳躍走送鍵，和送鍵路徑一樣要前景。
				var jumpDirect = RaceDirectDrive.Active;
				if (!jumpDirect && !canSendKeys) break;
				// 還在空中或正在下降就延到落地／Y 穩定那一幀再按，不放棄這個物件（規則見 JumpGate）。
				var hold = _jumpGate.Check();
				if (hold != JumpGate.Hold.None) {
					if (_jumpDeferKey != jumpKey) {
						_jumpDeferKey = jumpKey;
						_jumpDeferSince = nowTicks;
					}
					_jumpDeferHold = hold;
					if (JumpGate.KeepWaiting(hold, isBad, nowTicks - _jumpDeferSince)) break;
				}
				// 第一次用到的鍵 TryPress 只登記時間不按；跳躍等不起，先登記成「很久以前按過」。
				PressTime.TryAdd(Configuration.KC_SPACE, 0);
				if (!TryPress(Configuration.KC_SPACE)) break;
				if (_jumpDeferKey == jumpKey) {
					Log.Information($"[Jump] 延後起跳 {(nowTicks - _jumpDeferSince) / 10_000_000f:F2} 秒後按下：原因 {HoldText(_jumpDeferHold)}{(hold != JumpGate.Hold.None ? $"；陷阱只因下降最多延 {JumpGate.TrapDescendMaxTicks / 10_000_000f:F1} 秒，照按" : "")}、垂直速度 {_jumpGate.Vy:+0.0;-0.0;0.0} u/s");
					_jumpDeferKey = -1;
				}
				_jumpGate.OnJump(nowTicks, player.Position.Y);
				if (_jumpRecording) {
					_jumpArc.Supersede();
					FinishJumpRecord();
				}
				_jumpDirect = jumpDirect;
				_jumpStartTicks = nowTicks;
				BeginJumpCost(player, nowTicks, isBad, jumpId);
				var jumpFwd = isBad ? badFwd : goodFwd;
				Log.Information($"[Jump] 起跳：{(isBad ? "跳過" : "高處的")}{RaceAvoid.KindName(jumpId)}、前方 {jumpFwd:F1} 米、高低差 {jumpPos.Y - playerPos.Y:+0.0;-0.0;0.0}、速度 {CurrentSpeed:F1} u/s、體力 {(HpPercent < 0 ? "?" : $"{HpPercent:F0}%")}、{(jumpDirect ? "直送" : "送鍵")}、峰值時間 {Configuration.JumpPeakTime:F2} 秒（最高點對準物件的起跳距離 {RaceAvoid.JumpLead(CurrentSpeed, Configuration.JumpPeakTime, 0f):F1} 米）、垂直速度 {_jumpGate.Vy:+0.0;-0.0;0.0} u/s");
				_jumpKey = jumpKey;
				_jumpRecording = true;
				_jumpArc.Begin(nowTicks, player.Position.Y);
				break;
			}
			case Direction.Front:
			case Direction.InValid:
			default:
				// 好物件就在正前方（Front）時不照路線轉，直直撿。
				if (enterHold) {
					KeyUp(Configuration.KC_A);
					KeyUp(Configuration.KC_D);
				}
				if (_route.Track != null) {
					var steer = dir == Direction.Front ? 0 : _route.Decide(playerPos, progressPct, CurrentSpeed, (Environment.TickCount64 - _routeEpochMs) / 1000f, out _);
					if (steer != 0 && steer == guardSide) steer = 0;
					if (steer > 0) {
						KeyUp(Configuration.KC_A);
						TryPress(Configuration.KC_D);
					} else if (steer < 0) {
						KeyUp(Configuration.KC_D);
						TryPress(Configuration.KC_A);
					}
					break;
				}
				break;
		}
		endPress: ;
	}

	internal static bool InRace() => ClientState.TerritoryType is 389 or 390 or 391;

	private static RouteTrack[] RouteTracks() {
		if (_routeTracks != null) return _routeTracks;
		try {
			using var s = typeof(Plugin).Assembly.GetManifestResourceStream("ChocoboRoutes.bin") ?? throw new System.IO.FileNotFoundException("ChocoboRoutes.bin");
			_routeTracks = RaceRoutes.Parse(s);
		} catch (Exception e) {
			_routeTracks = [];
			Log.Warning(e, "[Route] 內建路線讀取失敗：沒有陷阱與撿東西時不轉向、推算名次顯示「?」");
		}
		return _routeTracks;
	}

	/// <summary>比賽資訊面板推算名次用的中間車道；沒有內建路線回 null。只在主執行緒呼叫。</summary>
	internal static RouteLane? RouteMidLane(ushort territory) {
		foreach (var t in RouteTracks())
			if (t.Territory == territory) return t.Lanes[t.Lanes.Length / 2];
		return null;
	}

	private static void StartRoute(ushort territory) {
		_route.Reset(null);
		_routeEpochMs = Environment.TickCount64;
		foreach (var t in RouteTracks()) {
			if (t.Territory != territory) continue;
			_route.Reset(t);
			Log.Info($"[Route] 沿內建路線跑：區域 {territory}、{t.Lanes.Length} 條車道");
			return;
		}
		Log.Info($"[Route] 區域 {territory} 沒有內建路線：沒有陷阱與撿東西時不轉向");
	}

	private static void SaveJumpCalibration() {
		if (!_jumpCalibrationDirty) return;
		_jumpCalibrationDirty = false;
		Configuration.Save();
	}

	// 換角色時等級要重新起算，否則上一個角色的 39 會和這個角色的 40 湊成「升級」。
	private static void OnLogout(int type, int code) => _lastRank = 0;

	// 函式特徵碼對不上時 CS 的成員函式指標是 null，直接呼叫＝崩潰；Instance() 解不出位址擲可攔的例外。
	private static unsafe long GoldSaucerCoin() {
		if (InventoryManager.MemberFunctionPointers.GetGoldSaucerCoin == null) return -1;
		try {
			var im = InventoryManager.Instance();
			return im == null ? -1 : im->GetGoldSaucerCoin();
		} catch (InvalidOperationException) {
			return -1;
		}
	}

	// 診斷用（每場一次）：結果視窗的 AtkValues 整份，字串截短；名次對不上時記進賽後那一行。
	private static unsafe string DumpAtkValues(AtkUnitBase* addon) {
		if (addon->AtkValues == null || addon->AtkValuesCount == 0) return "（沒有 AtkValues）";
		var n = Math.Min((int)addon->AtkValuesCount, 160);
		var sb = new System.Text.StringBuilder();
		sb.Append("共 ").Append(addon->AtkValuesCount).Append(" 格");
		for (var i = 0; i < n; i++) {
			ref var v = ref addon->AtkValues[i];
			var t = v.Type;
			sb.Append(' ').Append(i).Append('=');
			if (t == AtkValueType.Int) sb.Append(v.Int);
			else if (t == AtkValueType.UInt) sb.Append(v.UInt).Append('u');
			else if (t == AtkValueType.Bool) sb.Append(v.Byte != 0 ? "T" : "F");
			else if (t is AtkValueType.String or AtkValueType.ManagedString or AtkValueType.String8) {
				var str = v.String.Value == null ? "null" : v.String.ToString();
				sb.Append('"').Append(str.Length > 24 ? str[..24] : str).Append('"');
			} else sb.Append('#').Append((int)t);
		}
		return sb.ToString();
	}

	private static unsafe void CaptureResultWindow() {
		try {
			var ptr = GameGui.GetAddonByName("RaceChocoboResult", 1).Address;
			if (ptr == IntPtr.Zero) return;
			var addon = (AtkUnitBase*)ptr;
			_resultDump = DumpAtkValues(addon);
			_resultRank = ReadResultRank(addon, out _resultTime);
			ReadResultTable(addon);
		} catch (Exception e) {
			LogThrottled("CaptureResultWindow", e);
		}
	}

	// 另開方法：lambda 捕獲的區域變數會讓閉包在所在區塊一進入就配置，放在 CaptureResultWindow 裡＝比賽中每幀配置。
	private static unsafe void ReadResultTable(AtkUnitBase* addon) {
		_resultTableStageValid = false;
		_resultExp = -1;
		if (addon->AtkValues == null) return;
		var values = (nint)addon->AtkValues;
		var n = (int)addon->AtkValuesCount;
		_resultTableStageValid = RaceTactics.ResultTable(n, i => ResultInt(values, n, i), i => ResultString(values, n, i), _resultTableStage);
		if (ResultInt(values, n, 0) is { } e0 && ResultInt(values, n, 4) is { } e4 && e0 >= 0 && e4 >= 0) _resultExp = e0 + e4;
	}

	private static unsafe int ReadResultRank(AtkUnitBase* addon, out string? time) {
		time = null;
		if (addon->AtkValues == null) return -1;
		var values = (nint)addon->AtkValues;
		var n = (int)addon->AtkValuesCount;
		return RaceTactics.ResultRank(n, i => ResultInt(values, n, i), i => ResultString(values, n, i), out time);
	}

	private static unsafe int? ResultInt(nint values, int n, int i) {
		if (i < 0 || i >= n) return null;
		ref var v = ref ((AtkValue*)values)[i];
		return v.Type == AtkValueType.Int ? v.Int : null;
	}

	private static unsafe string? ResultString(nint values, int n, int i) {
		if (i < 0 || i >= n) return null;
		ref var v = ref ((AtkValue*)values)[i];
		if (v.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.String8)) return null;
		return v.String.Value == null ? null : v.String.ToString();
	}

	private static unsafe (short exp, short max) GetCurrentExp() {
		if (!RaceChocoboManagerAvailable) return (0, 0);
		var mgr = RaceChocoboManager.Instance();
		return (mgr->ExperienceCurrent, mgr->ExperienceMax);
	}

	// 離開賽道時（主執行緒的 TerritoryChanged）記一場：最近紀錄、累計、本次執行中才計入本次；結果視窗那 8 列換成「上一場」。
	private static void RecordRace(ushort territory, int exp) {
		var rec = new RaceRecord {
			At = DateTimeOffset.Now.ToUnixTimeSeconds(),
			Territory = territory,
			Rank = _resultRank,
			Time = _resultRank > 0 ? _resultTime : null,
			Exp = exp,
		};
		if (_resultTableStageValid) rec.HasGaps = RaceTactics.ResultGaps(_resultTableStage, out rec.BehindFirst, out rec.VsMedian);
		RaceStats.Record(Configuration.RaceHistory, Configuration.TotalTally, SessionActive ? Configuration.RunTally : null, rec);
		LastResultSeen = _resultDump != null;
		LastResultTableValid = _resultTableStageValid;
		LastResultTerritory = territory;
		LastResultRecord = rec;
		if (_resultTableStageValid) Array.Copy(_resultTableStage, LastResultTable, LastResultTable.Length);
		_resultTableStageValid = false;
		Configuration.Save();
	}

	private static void TerritoryChanged(ushort u) {
		// 換區就作廢所有還在等的延遲動作（延遲開始、延遲匹配、補按參加）。
		var ticket = DelayTicket.Advance();
		if (InRace()) {
			_raceStartTerritory = u;
			TrackMemory.StartRace();
			ResetTactics();
			_raceEnteredTicks = NowTicks();
			(_expOnRaceEnter, _expMaxOnRaceEnter) = GetCurrentExp();
			_mgpOnRaceEnter = GoldSaucerCoin();
			_resultDump = null;
			_resultRank = -1;
			_resultExp = -1;
			_resultTableStageValid = false;
			RaceSerial++;
			ResetRaceSteering();
			StartRoute(u);
			// 帶延遲的 RunOnTick：驗票與設旗標都在主執行緒，和離開賽道那一支之間沒有先後空窗。
			_ = Framework.RunOnTick(() => {
				if (DelayTicket.IsCurrent(ticket) && SessionActive && !StopLatched && InRace()) isRunning = true;
			}, TimeSpan.FromSeconds(Configuration.RaceStartWait));
		} else {
			if (isRunning) {
				isRunning = false;
				foreach (var code in PressTime.Keys)
					KeyUp(code);
			}
			// 離開前 isRunning 已經被關掉（升到 40 級、取消啟用）時上面那段不會跑，這裡補放開。
			ReleaseHeldKeys();
			var raceTerritory = _raceStartTerritory;
			if (_raceStartTerritory != 0) {
				TrackMemory.EndRace(_raceStartTerritory);
				if (Configuration.SmartItemSkill && _slotLayoutLogged)
					Log.Info($"[Tactics] 本場身上出現過的賽鳥狀態：{_raceStatusSeen}；遊戲能力狀態{(_actionStatusDistrust ? "不可信，改用按過沒" : _actionStatusEverReady ? "正常" : "沒回報過可用")}；最後讀到進度 {ProgressText(RaceProgressPct)}");
				if (Configuration.SmartPacing) LogPaceSummary();
				RaceDirectDrive.LogRaceSummary();
				LogJumpSummary();
				ResetTactics();
				_raceStartTerritory = 0;
			}
			SaveJumpCalibration();
			var expKnown = false;
			if (_expOnRaceEnter > 0 || _expMaxOnRaceEnter > 0) {
				var (expAfter, maxAfter) = GetCurrentExp();
				if (maxAfter == _expMaxOnRaceEnter)
					LastRaceExpGain = expAfter >= _expOnRaceEnter ? expAfter - _expOnRaceEnter : 0;
				else
					LastRaceExpGain = _expMaxOnRaceEnter - _expOnRaceEnter + expAfter;
				_expOnRaceEnter = 0;
				_expMaxOnRaceEnter = 0;
				expKnown = true;
			}
			if (_route.Track != null) {
				Log.Info($"[Route] 本場沿內建路線：換線 {_route.LaneChanges} 次、跟丟重找 {_route.Reacquires} 次、平均離目標車道 {(_route.ErrSamples > 0 ? $"{_route.ErrSum / _route.ErrSamples:F1}" : "?")} 米");
				_route.Reset(null);
			}
			if (raceTerritory != 0) RecordRace(raceTerritory, expKnown ? LastRaceExpGain : _resultExp);
			if (_mgpOnRaceEnter >= 0 || _resultDump != null) {
				var mgp = GoldSaucerCoin();
				// 自己那一列（[9]）只在兩場最後一名的資料對過：先每場附整份結果視窗，非最後一名的場次對過再拿掉。
				var rank = _resultRank > 0 ? $"名次 第{_resultRank}（{_resultTime ?? "?"}）；結果視窗資料：{_resultDump}" : $"名次 ?（結果視窗資料：{_resultDump ?? "沒看到結果視窗"}）";
				Log.Info($"[Result] 本場：{rank}、獲得 MGP {(mgp >= 0 && _mgpOnRaceEnter >= 0 ? (mgp - _mgpOnRaceEnter).ToString() : "?")}、經驗 {(expKnown ? LastRaceExpGain.ToString() : "?")}");
				_mgpOnRaceEnter = -1;
				_resultDump = null;
				_resultRank = -1;
			}
		}
		if (Configuration.AutoDuty && InAutoDutyTerritory()) {
			// 🔴 帶延遲的 RunOnTick（理由同 RequestRace 裡那一處）：卸載期回已取消的 Task，委派不會執行，
			//    不會在執行緒池上跑 RequestRace() 的原生記憶體存取。
			// 📌 Configuration.Enabled 的判斷刻意留在委派**裡面**，維持舊行為的
			//    「等完才看使用者當下有沒有關掉功能」，不是在排程當下先看一次。
			_ = Framework.RunOnTick(() => {
				if (!DelayTicket.IsCurrent(ticket)) return;
				if (Configuration.Enabled && Configuration.AutoDuty && SessionActive && !StopLatched) RequestRace();
			}, TimeSpan.FromSeconds(Configuration.AutoDutyWait));
		}
	}

	[DllImport("user32.dll")]
	private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string? lpszWindow);

	[DllImport("user32.dll")]
	private static extern int GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

	private static void TryFindGameWindow(out IntPtr hwnd) {
		hwnd = IntPtr.Zero;
		while (true) {
			hwnd = FindWindowEx(IntPtr.Zero, hwnd, "FFXIVGAME", null);
			if (hwnd == IntPtr.Zero) break;
			GetWindowThreadProcessId(hwnd, out var pid);
			if (pid == Environment.ProcessId) break;
		}
	}

	private void OnCommand(string command, string args) => _mainWindow.Toggle();

	private void OnCommand() => _mainWindow.Toggle();

	internal class AtkResNodeWrapper {
		public unsafe readonly AtkResNode* Node;

		public unsafe AtkResNodeWrapper(AtkResNode* node) {
			Node = node;
		}
	}
}