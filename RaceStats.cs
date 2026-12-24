using System;
using System.Collections.Generic;
using System.Globalization;

namespace LatihasChocobo;

// 本檔假設與契約：
// - 純資料，不碰 Dalamud／遊戲（離線探針直接編進來）；存在 MConfiguration（Dalamud 的 Newtonsoft 設定檔）。
// - 只有公開欄位會存檔，改名＝舊紀錄靜默歸零；私有欄位是顯示用快取，不存檔。
// - 名次 1～8、-1＝不知道；經驗 -1＝不知道；時間是 Unix 秒。

/// <summary>一場比賽的紀錄（最近 10 場）。</summary>
public sealed class RaceRecord {
	public long At;
	public ushort Territory;
	public int Rank = -1;
	public string? Time;
	public int Exp = -1;
	// 落後第一名、與對手中位數差（秒，正＝比較慢）；HasGaps＝false（含舊紀錄）＝讀不到。
	public bool HasGaps;
	public float BehindFirst, VsMedian;

	private string? _when;

	public string WhenLabel() => _when ??= RaceStats.LocalLabel(At);
}

/// <summary>戰績：場數、各名次次數、累計經驗。<see cref="Ended"/> 只給「本次執行」用（按「停止」後下次「開始」才重算）。</summary>
public sealed class RaceTally {
	public long Since;
	public bool Ended = true;
	public int Races;
	public int[] RankCounts = new int[RaceTactics.ResultRows];
	public long Exp;
	public int ExpRaces;

	private long _sinceFor = -1;
	private string _sinceLabel = "?";

	public void Add(int rank, int exp) {
		Races++;
		if (rank is >= 1 and <= RaceTactics.ResultRows) RankCounts[rank - 1]++;
		if (exp < 0) return;
		Exp += exp;
		ExpRaces++;
	}

	public int KnownRanks() {
		var n = 0;
		foreach (var c in RankCounts) n += c;
		return n;
	}

	/// <summary>名次讀得到的場次的平均；一場都沒有回 -1。</summary>
	public float AverageRank() {
		long sum = 0, n = 0;
		for (var i = 0; i < RankCounts.Length; i++) {
			sum += (long)(i + 1) * RankCounts[i];
			n += RankCounts[i];
		}
		return n == 0 ? -1 : (float)sum / n;
	}

	public void Reset(long now) {
		Since = now;
		Ended = false;
		Races = 0;
		Array.Clear(RankCounts);
		Exp = 0;
		ExpRaces = 0;
	}

	public string SinceLabel() {
		if (_sinceFor == Since) return _sinceLabel;
		_sinceFor = Since;
		return _sinceLabel = Since > 0 ? RaceStats.LocalLabel(Since) : "?";
	}

	// 舊設定沒有這欄或手改過：補成 8 格，保留讀得到的部分。
	public void Normalize() {
		if (RankCounts is { Length: RaceTactics.ResultRows }) return;
		var a = new int[RaceTactics.ResultRows];
		if (RankCounts != null) Array.Copy(RankCounts, a, Math.Min(a.Length, RankCounts.Length));
		RankCounts = a;
	}
}

internal static class RaceStats {
	public const int HistoryMax = 10;

	/// <summary>記一場：最近紀錄插在最前面、超過 10 場丟最舊；<paramref name="run"/> 為 null＝不在本次執行中，不計入本次。</summary>
	public static void Record(List<RaceRecord> history, RaceTally total, RaceTally? run, RaceRecord rec) {
		history.Insert(0, rec);
		if (history.Count > HistoryMax) history.RemoveRange(HistoryMax, history.Count - HistoryMax);
		total.Add(rec.Rank, rec.Exp);
		run?.Add(rec.Rank, rec.Exp);
	}

	// 賽道名＝GoldSaucerTextData 12～14（exd-tc 7.30）；區域對賽道依地區（s1＝拉諾西亞、w1＝薩納蘭、f1＝黑衣森林）。
	public static string TrackName(ushort territory) => territory switch {
		389 => "太陽海岸",
		390 => "荒野大道",
		391 => "恬靜小路",
		_ => "?",
	};

	public static string LocalLabel(long unixSeconds) =>
		DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
}
