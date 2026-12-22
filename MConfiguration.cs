using System;
using Dalamud.Configuration;

namespace LatihasChocobo;

[Serializable]
public class MConfiguration : IPluginConfiguration {
	public string AutoDutyTerritory = "";
	public bool Enabled, AutoDuty, AutoUseItem = true, DisableSpeedUpWhenLowHP = true, EnableSpeedUpWhenHighHP = true, MaxLevelMode;
	public bool BoundaryMode;
	public int BoundaryPhase; // 1=靠左, 2=靠右, 0=未啟動
	public float JumpPeakTime = 0.5f;   // 按下跳躍到最高點的秒數（自動校正）
	public float JumpPeakHeight = 3f;   // 最高點相對起跳的高度差（u）
	public int PressMs = 30, AutoDutyWait = 5, CcbMaxStar = 1;
	// 進賽道後到開始自動操作的等待秒數；-1＝舊設定沒有這欄，Normalize 時沿用 AutoDutyWait（維持兩處同值的既有行為）。
	public int RaceStartWait = -1;
	// 改成每次手動「開始」的一次性提示是否已顯示過（舊設定沒有這欄＝false）。
	public bool ManualStartNoticeShown;
	public int KC_A = 65, KC_D = 68, KC_W = 87, KC_SPACE = 32, KC_1 = 49, KC_2 = 50, KC_3 = 51;
	// 道具／能力依種類與局面挑時機；關掉＝舊做法（道具每 10 秒、技能 2 每 20 秒）。
	public bool SmartItemSkill = true;
	// 道具／技能直接觸發寵物熱鍵列那一格（不送鍵、不需前景）；找不到函式或格子時退回送鍵。關掉＝一律送鍵。
	public bool DirectHotbar = true;
	// 加速／轉向／跳躍改由遊戲的賽鳥輸入處理函式直接送指令（不送鍵、不需前景）；找不到函式＝退回送鍵。預設關。
	public bool DirectMovement;
	// 配速看體力＋進度（Saucy 做法）；開著時不使用 SpeedHighW、DisableSpeedUpWhenLowHP、EnableSpeedUpWhenHighHP。關掉＝舊做法。
	public bool SmartPacing = true;
	// 沒有即時物件要閃或要撿時，沿內建車道路線（彎道走內側）轉向；關掉＝舊做法（賽道記憶）。
	public bool TrackRoutes = true;
	public float SpeedHighW = 5f;
	public int Version { get; set; }
	public void Save() => Plugin.PluginInterface.SavePluginConfig(this);

	// RunOnTick 的延遲小於 0 會擲例外、等於 0 會在卸載期就地執行，所以等待至少 1 秒；上限避免超過 Task.Delay 的範圍。
	public const int MinWaitSeconds = 1, MaxWaitSeconds = 3600, MinPressMs = 1, MaxPressMs = 100_000;

	public void Normalize() {
		if (RaceStartWait < 0) RaceStartWait = AutoDutyWait;
		AutoDutyWait = Math.Clamp(AutoDutyWait, MinWaitSeconds, MaxWaitSeconds);
		RaceStartWait = Math.Clamp(RaceStartWait, MinWaitSeconds, MaxWaitSeconds);
		PressMs = Math.Clamp(PressMs, MinPressMs, MaxPressMs);
	}
}