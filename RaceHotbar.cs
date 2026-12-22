using System;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using HotbarSlotType = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlotType;

namespace LatihasChocobo;

/// <summary>
/// 比賽中的寵物熱鍵列＝賽鳥技能列：種類 ChocoboRaceItem 的格是道具（編號＝ChocoboRaceItem 列號，0＝沒道具），
/// ChocoboRaceAbility 的格照格位順序當技能 2、技能 3（編號＝ChocoboRaceAbility 列號）。
/// <see cref="Execute"/>＝玩家點那一格：遊戲自己轉成 UseAction 並驗證，不經鍵盤、不需要遊戲在前景。
/// 模組指標每次呼叫都從 Instance() 重取、不跨幀保存；跨幀只留格位索引與內容。只在主執行緒呼叫。
/// </summary>
internal static unsafe class RaceHotbar {
	internal enum ReadStatus { Ok, NoFunction, NoModule, NoRaceSlots }

	// 最近一次 Read 的結果：索引 -1＝沒有這一格。
	internal static int ItemSlot = -1, Ability2Slot = -1, Ability3Slot = -1;
	internal static int Item, Ability2, Ability3;
	internal static ReadStatus LastStatus = ReadStatus.NoModule;

	internal static ReadStatus Read() {
		ItemSlot = Ability2Slot = Ability3Slot = -1;
		Item = Ability2 = Ability3 = 0;
		return LastStatus = ReadCore();
	}

	private static ReadStatus ReadCore() {
		if (RaptureHotbarModule.MemberFunctionPointers.ExecuteSlot == null) return ReadStatus.NoFunction;
		var hb = Module();
		if (hb == null) return ReadStatus.NoModule;
		for (uint i = 0; i < 16; i++) {
			var slot = hb->PetHotbar.GetHotbarSlot(i);
			if (slot == null) continue;
			if (slot->CommandType == HotbarSlotType.ChocoboRaceItem) {
				if (ItemSlot >= 0) continue;
				ItemSlot = (int)i;
				Item = (int)slot->CommandId;
			} else if (slot->CommandType == HotbarSlotType.ChocoboRaceAbility && slot->CommandId != 0) {
				if (Ability2Slot < 0) {
					Ability2Slot = (int)i;
					Ability2 = (int)slot->CommandId;
				} else if (Ability3Slot < 0) {
					Ability3Slot = (int)i;
					Ability3 = (int)slot->CommandId;
				}
			}
		}
		return ItemSlot < 0 && Ability2Slot < 0 ? ReadStatus.NoRaceSlots : ReadStatus.Ok;
	}

	// CS 的 Instance() 在位址解不出時擲可攔的例外，不回 null。
	private static RaptureHotbarModule* Module() {
		try {
			return RaptureHotbarModule.Instance();
		} catch (InvalidOperationException) {
			return null;
		}
	}

	/// <summary>重取模組、確認那一格的種類與編號這一刻仍相同才觸發。回 false＝沒觸發（呼叫端可改送鍵）。</summary>
	internal static bool Execute(int index, HotbarSlotType type, int id) {
		if (index is < 0 or > 15 || id <= 0 || RaptureHotbarModule.MemberFunctionPointers.ExecuteSlot == null) return false;
		var hb = Module();
		if (hb == null) return false;
		var slot = hb->PetHotbar.GetHotbarSlot((uint)index);
		if (slot == null || slot->CommandType != type || slot->CommandId != (uint)id) return false;
		hb->ExecuteSlot(slot);
		return true;
	}
}
