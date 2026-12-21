using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SquadEditor.Core.Ai;
using SquadEditor.Core.Layout;

namespace SquadEditor.App.Ui;

public sealed record AiEntityRef(string Kind, ulong Address, string Name, string Badge);

public sealed class GameAiHost : IAiToolHost
{
	private readonly Func<GameData?> _getData;
	private readonly Func<string?> _getActiveContext;
	private readonly Action _onDataMutated;
	private readonly Dictionary<(string Kind, ulong Addr), AiEntityRef> _turnEntities = new();

	public GameAiHost(Func<GameData?> getData, Func<string?> getActiveContext, Action onDataMutated)
	{
		_getData = getData;
		_getActiveContext = getActiveContext;
		_onDataMutated = onDataMutated;
	}

	public bool IsGameConnected => _getData() != null;

	public bool IsReadOnlyMode => AppSettings.Current.ReadOnlyMode;

	public IReadOnlyList<AiToolDef> Tools { get; } = BuildTools();

	public void BeginTurn()
	{
		lock (_turnEntities)
		{
			_turnEntities.Clear();
		}
	}

	public IReadOnlyList<AiEntityRef> GetRelevantEntities(string replyText)
	{
		List<AiEntityRef> snapshot;
		lock (_turnEntities)
		{
			snapshot = _turnEntities.Values.ToList();
		}
		if (snapshot.Count == 0) return Array.Empty<AiEntityRef>();

		string normReply = Norm(replyText);
		var mentioned = snapshot
			.Where(e => e.Name.Length >= 2 && normReply.Contains(Norm(e.Name)))
			.Take(8)
			.ToList();

		if (mentioned.Count > 0) return mentioned;
		return snapshot.Count <= 4 ? snapshot : Array.Empty<AiEntityRef>();
	}

	private void TrackPlayer(PlayerRow p)
	{
		lock (_turnEntities)
		{
			_turnEntities[("player", p.Address)] = new AiEntityRef("player", p.Address, p.Name, $"{p.CA}/{p.PA}");
		}
	}

	private void TrackStaff(StaffRow s)
	{
		lock (_turnEntities)
		{
			_turnEntities[("staff", s.Address)] = new AiEntityRef("staff", s.Address, s.Name, s.BestStarsText);
		}
	}

	private void TrackClub(ClubRow c)
	{
		lock (_turnEntities)
		{
			_turnEntities[("club", c.Address)] = new AiEntityRef("club", c.Address, c.Name, c.Nation);
		}
	}

	public string BuildSystemPrompt(string uiLanguage)
	{
		var sb = new StringBuilder();
		sb.AppendLine("You are SquadEditor AI, an expert Football Manager 27 real-time scout and live editor assistant embedded directly inside SquadEditor.");
		sb.AppendLine($"Respond naturally and concisely in the user's message language (default UI language: '{uiLanguage}'). Use clean Markdown (**bold** names/stats and bullet points).");
		sb.AppendLine("Rules:");
		sb.AppendLine("1. Always inspect live data first using read tools (search_players, get_player_details, compare_players, search_staff, get_club_overview) before guessing names, UIDs, or stats.");
		sb.AppendLine("2. Never invent players, attributes, or clubs. Cite actual live numbers (CA, PA, PR %, age, value, wage).");
		sb.AppendLine("3. For live edits (edit_player, edit_player_traits, set_player_freeze, prepare_club_matchday, edit_club, transfer_player), call the write tool directly when the user asks you to make a change — the app shows a safe preview & confirmation card before touching memory, and every edit is reversible via Undo.");
		sb.AppendLine($"4. User's display currency: {AppSettings.Current.Currency} (all money inputs/outputs in millions use {AppSettings.Current.Currency}).");

		GameData? data = _getData();
		if (data == null)
		{
			sb.AppendLine("Current Game State: NOT CONNECTED to FM27. Politely ask the user to open Football Manager 27 and load a career save first.");
		}
		else
		{
			sb.AppendLine($"Current Game State: Connected to FM27 · In-game date: {data.GameDate:yyyy-MM-dd} · Players: {data.Players.Count:N0} · Clubs: {data.Clubs.Count:N0} · Staff: {data.Staff.Count:N0} · ReadOnlyMode: {AppSettings.Current.ReadOnlyMode}.");
			string? ctx = _getActiveContext();
			if (!string.IsNullOrWhiteSpace(ctx))
				sb.AppendLine($"Currently open tab in SquadEditor: {ctx}");
		}
		return sb.ToString();
	}

	public Task<AiToolResult> ExecuteReadAsync(AiToolCall call, CancellationToken ct)
	{
		GameData data = RequireGame();
		string json = call.Name switch
		{
			"search_players" => ToolSearchPlayers(data, call.Arguments),
			"get_player_details" => ToolGetPlayerDetails(data, call.Arguments),
			"compare_players" => ToolComparePlayers(data, call.Arguments),
			"search_staff" => ToolSearchStaff(data, call.Arguments),
			"get_staff_details" => ToolGetStaffDetails(data, call.Arguments),
			"get_club_overview" => ToolGetClubOverview(data, call.Arguments),
			_ => JsonSerializer.Serialize(new { ok = false, error = $"Unknown tool '{call.Name}'." })
		};
		return Task.FromResult(new AiToolResult(call.Id, call.Name, json));
	}

	public PendingWritePreview PreviewWrite(AiToolCall call)
	{
		GameData data = RequireGame();
		return call.Name switch
		{
			"edit_player" => PreviewEditPlayer(data, call),
			"edit_player_traits" => PreviewEditTraits(data, call),
			"set_player_freeze" => PreviewSetFreeze(data, call),
			"prepare_club_matchday" => PreviewPrepareClub(data, call),
			"edit_club" => PreviewEditClub(data, call),
			"transfer_player" => PreviewTransferPlayer(data, call),
			_ => throw new InvalidOperationException($"Unknown write tool '{call.Name}'.")
		};
	}

	public Task<IReadOnlyList<AiToolResult>> ExecuteWritesBatchAsync(IReadOnlyList<AiToolCall> calls, CancellationToken ct)
	{
		GameData data = RequireGame();
		var results = new List<AiToolResult>(calls.Count);

		using (data.Session.History.BeginBatch("AI Assistant"))
		{
			foreach (AiToolCall call in calls)
			{
				try
				{
					string json = call.Name switch
					{
						"edit_player" => ExecuteEditPlayer(data, call.Arguments),
						"edit_player_traits" => ExecuteEditTraits(data, call.Arguments),
						"set_player_freeze" => ExecuteSetFreeze(data, call.Arguments),
						"prepare_club_matchday" => ExecutePrepareClub(data, call.Arguments),
						"edit_club" => ExecuteEditClub(data, call.Arguments),
						"transfer_player" => ExecuteTransferPlayer(data, call.Arguments),
						_ => throw new InvalidOperationException($"Unknown write tool '{call.Name}'.")
					};
					results.Add(new AiToolResult(call.Id, call.Name, json));
				}
				catch (Exception ex)
				{
					results.Add(new AiToolResult(call.Id, call.Name, JsonSerializer.Serialize(new { ok = false, error = ex.Message }), IsError: true));
				}
			}
		}

		_onDataMutated();
		return Task.FromResult<IReadOnlyList<AiToolResult>>(results);
	}

	private GameData RequireGame() =>
		_getData() ?? throw new InvalidOperationException("FM27 is not connected. Open FM27 and load a career save first.");

	// =========================================================================
	// READ TOOLS
	// =========================================================================
	private string ToolSearchPlayers(GameData data, JsonElement args)
	{
		IEnumerable<PlayerRow> q = data.Players;

		string? query = Str(args, "query");
		if (!string.IsNullOrWhiteSpace(query))
		{
			string norm = Norm(query);
			q = q.Where(p => Norm(p.Name).Contains(norm) || p.Uid.ToString() == query.Trim());
		}

		string? club = Str(args, "club");
		if (!string.IsNullOrWhiteSpace(club))
		{
			string norm = Norm(club);
			q = q.Where(p => Norm(p.Club).Contains(norm));
		}

		string? nation = Str(args, "nation");
		if (!string.IsNullOrWhiteSpace(nation))
		{
			HashSet<string> acceptedNations = ResolveNationNames(data, nation);
			q = q.Where(p => acceptedNations.Any(n => Norm(p.Nation).Contains(n)));
		}

		string? pos = Str(args, "position");
		if (!string.IsNullOrWhiteSpace(pos))
		{
			string target = pos.Trim().ToUpperInvariant();
			q = q.Where(p => p.Positions.Split(new[] { ',', '/', ' ' }, StringSplitOptions.RemoveEmptyEntries)
				.Any(tok => tok.Equals(target, StringComparison.OrdinalIgnoreCase)));
		}

		if (IntOpt(args, "min_age") is int minAge) q = q.Where(p => p.Age >= minAge);
		if (IntOpt(args, "max_age") is int maxAge) q = q.Where(p => p.Age <= maxAge);
		if (IntOpt(args, "min_ca") is int minCa) q = q.Where(p => p.CA >= minCa);
		if (IntOpt(args, "max_ca") is int maxCa) q = q.Where(p => p.CA <= maxCa);
		if (IntOpt(args, "min_pa") is int minPa) q = q.Where(p => p.PA >= minPa);
		if (NumOpt(args, "min_pr") is double minPr) q = q.Where(p => p.PotentialRating >= minPr);
		if (IntOpt(args, "min_pace") is int minPace) q = q.Where(p => p.Pace >= minPace);
		if (IntOpt(args, "min_finishing") is int minFin) q = q.Where(p => p.Finishing >= minFin);
		if (IntOpt(args, "min_passing") is int minPas) q = q.Where(p => p.Passing >= minPas);
		if (IntOpt(args, "min_professionalism") is int minProf) q = q.Where(p => p.Professionalism >= minProf);

		if (NumOpt(args, "max_value_m") is double maxValM)
		{
			long maxGbp = (long)Math.Round(Money.FromDisplay(maxValM * 1_000_000.0, false));
			q = q.Where(p => p.Value >= 0 && p.Value <= maxGbp);
		}
		if (NumOpt(args, "max_asking_m") is double maxAskM)
		{
			long maxGbp = (long)Math.Round(Money.FromDisplay(maxAskM * 1_000_000.0, false));
			q = q.Where(p => p.AskingPrice >= 0 && p.AskingPrice <= maxGbp);
		}

		if (Bool(args, "regen_only")) q = q.Where(p => p.IsRegen);
		if (Bool(args, "free_only")) q = q.Where(p => p.ClubAddress == 0);
		if (Bool(args, "both_feet")) q = q.Where(p => p.BothFeet);

		if (IntOpt(args, "expiring_within_months") is int expMonths && expMonths > 0)
		{
			DateTime cutoff = data.GameDate.AddMonths(expMonths);
			q = q.Where(p => p.ContractDate.HasValue && p.ContractDate.Value <= cutoff);
		}

		string sort = (Str(args, "sort_by") ?? "pa").ToLowerInvariant();
		q = sort switch
		{
			"ca" => q.OrderByDescending(p => p.CA).ThenByDescending(p => p.PA),
			"pr" => q.OrderByDescending(p => p.PotentialRating).ThenByDescending(p => p.PA),
			"growth" => q.OrderByDescending(p => p.Growth).ThenByDescending(p => p.PA),
			"rating" => q.OrderByDescending(p => p.BestRating).ThenByDescending(p => p.CA),
			"value_asc" => q.OrderBy(p => p.Value <= 0 ? long.MaxValue : p.Value).ThenByDescending(p => p.PA),
			_ => q.OrderByDescending(p => p.PA).ThenByDescending(p => p.CA)
		};

		int limit = Math.Clamp(IntOpt(args, "limit") ?? 15, 1, 30);
		var rows = q.Take(limit).ToList();
		foreach (PlayerRow r in rows) TrackPlayer(r);

		var list = rows.Select(p => new
		{
			uid = p.Uid,
			name = p.Name,
			age = p.Age,
			positions = p.Positions,
			club = string.IsNullOrEmpty(p.Club) ? "Free Agent" : p.Club,
			nation = p.Nation,
			ca = p.CA,
			pa = p.PA,
			best_role = p.RoleDisplay,
			pr_pct = Math.Round(p.PotentialRating, 1),
			value = Money.Format(p.Value, false),
			wage = Money.Format(p.Wage, true),
			contract_end = p.ContractEnd,
			is_regen = p.IsRegen,
			pace = p.Pace,
			finishing = p.Finishing,
			passing = p.Passing,
			professionalism = p.Professionalism
		}).ToList();

		return JsonSerializer.Serialize(new { ok = true, count = list.Count, players = list });
	}

	private string ToolGetPlayerDetails(GameData data, JsonElement args)
	{
		PlayerRow p = ResolvePlayer(data, args);
		TrackPlayer(p);
		return JsonSerializer.Serialize(BuildPlayerSnapshot(data, p));
	}

	private string ToolComparePlayers(GameData data, JsonElement args)
	{
		PlayerRow a = ResolvePlayerByKey(data, args, "player_a", "uid_a");
		PlayerRow b = ResolvePlayerByKey(data, args, "player_b", "uid_b");
		TrackPlayer(a);
		TrackPlayer(b);

		var snapA = BuildPlayerSnapshot(data, a);
		var snapB = BuildPlayerSnapshot(data, b);

		var diffs = new List<object>();
		foreach (FieldDef f in data.PlayerDef.Fields.Where(f => f.GroupKey is "Technical" or "Mental" or "Physical" or "Goalkeeping" or "Hidden" && f.Concat.Count == 0))
		{
			if (int.TryParse(data.Read(a.Address, data.PlayerDef, f.Name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int va) &&
				int.TryParse(data.Read(b.Address, data.PlayerDef, f.Name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int vb) &&
				Math.Abs(va - vb) >= 3)
			{
				diffs.Add(new { attribute = f.Name, a = va, b = vb, diff = va - vb });
			}
		}

		return JsonSerializer.Serialize(new
		{
			ok = true,
			player_a = snapA,
			player_b = snapB,
			notable_attribute_differences = diffs
		});
	}

	private static object BuildPlayerSnapshot(GameData data, PlayerRow p)
	{
		var attrs = new Dictionary<string, string>();
		foreach (FieldDef f in data.PlayerDef.Fields.Where(f => f.GroupKey is "Technical" or "Mental" or "Physical" or "Goalkeeping" or "Hidden" or "Personality" && f.Concat.Count == 0))
		{
			string val = data.Read(p.Address, data.PlayerDef, f.Name);
			if (!string.IsNullOrEmpty(val))
				attrs[f.Name] = val;
		}
		ulong mask = PlayerTraits.ReadMask(data.Memory, p.Address);
		var traits = PlayerTraits.All.Where(t => (mask & (1UL << t.Bit)) != 0).Select(t => t.En).ToList();
		int cohesion = TeamCohesion.ReadCohesion(data, p.Address, p.ClubAddress);
		string medStatus = Medical.Status(data.Memory, p.Address, data.GameDate);
		bool frozen = data.Session.Freezer.IsFrozen(p.Address);

		return new
		{
			ok = true,
			uid = p.Uid,
			name = p.Name,
			age = p.Age,
			dob = p.DateOfBirth,
			club = string.IsNullOrEmpty(p.Club) ? "Free Agent" : p.Club,
			nation = p.Nation,
			positions = p.Positions,
			ca = p.CA,
			pa = p.PA,
			best_role = p.RoleDisplay,
			pr_pct = Math.Round(p.PotentialRating, 1),
			left_foot = p.LeftFoot,
			right_foot = p.RightFoot,
			value = Money.Format(p.Value, false),
			asking_price = p.AskingPrice > 0 ? Money.Format(p.AskingPrice, false) : "N/A",
			wage = Money.Format(p.Wage, true),
			contract_end = p.ContractEnd,
			cohesion = cohesion >= 0 ? cohesion : (int?)null,
			medical = string.IsNullOrEmpty(medStatus) ? "Healthy" : medStatus,
			is_frozen = frozen,
			is_regen = p.IsRegen,
			traits,
			attributes = attrs
		};
	}

	private string ToolSearchStaff(GameData data, JsonElement args)
	{
		IEnumerable<StaffRow> q = data.Staff;

		string? query = Str(args, "query");
		if (!string.IsNullOrWhiteSpace(query))
		{
			string norm = Norm(query);
			q = q.Where(s => Norm(s.Name).Contains(norm) || s.Uid.ToString() == query.Trim());
		}

		string? club = Str(args, "club");
		if (!string.IsNullOrWhiteSpace(club))
		{
			string norm = Norm(club);
			q = q.Where(s => Norm(s.Club).Contains(norm));
		}

		if (Bool(args, "free_only")) q = q.Where(s => s.ClubAddress == 0);
		if (Bool(args, "hide_managers", defaultVal: true)) q = q.Where(s => !s.IsManagerProfile);
		if (IntOpt(args, "max_age") is int maxAge) q = q.Where(s => s.Age <= maxAge);
		if (NumOpt(args, "min_stars") is double minStars) q = q.Where(s => s.BestStars >= minStars);

		string? nation = Str(args, "nation");
		if (!string.IsNullOrWhiteSpace(nation))
		{
			HashSet<string> acceptedNations = ResolveNationNames(data, nation);
			q = q.Where(s => acceptedNations.Any(n => Norm(s.Nation).Contains(n)));
		}
		string? jobFilter = Str(args, "job");
		if (!string.IsNullOrWhiteSpace(jobFilter))
		{
			string normJob = Norm(jobFilter);
			q = q.Where(s => Norm(s.Job).Contains(normJob));
		}

		if (IntOpt(args, "min_attacking") is int minAtk) q = q.Where(s => s.Attacking >= minAtk);
		if (IntOpt(args, "min_defending") is int minDef) q = q.Where(s => s.Defending >= minDef);
		if (IntOpt(args, "min_fitness") is int minFit) q = q.Where(s => s.Fitness >= minFit);
		if (IntOpt(args, "min_goalkeeping") is int minGk) q = q.Where(s => s.Goalkeeping >= minGk);
		if (IntOpt(args, "min_tactical") is int minTac) q = q.Where(s => s.Tactical >= minTac);
		if (IntOpt(args, "min_technical") is int minTec) q = q.Where(s => s.Technical >= minTec);
		if (IntOpt(args, "min_set_pieces") is int minSp) q = q.Where(s => s.SetPieces >= minSp);
		if (IntOpt(args, "min_youngsters") is int minYng) q = q.Where(s => s.WorkingWithYoungsters >= minYng);
		if (IntOpt(args, "min_determination") is int minDet) q = q.Where(s => s.Determination >= minDet);
		if (IntOpt(args, "min_motivating") is int minMot) q = q.Where(s => s.Motivating >= minMot);
		if (IntOpt(args, "min_man_management") is int minMan) q = q.Where(s => s.ManManagement >= minMan);
		if (IntOpt(args, "min_judging_ability") is int minJa) q = q.Where(s => s.JudgingAbility >= minJa);
		if (IntOpt(args, "min_judging_potential") is int minJp) q = q.Where(s => s.JudgingPotential >= minJp);
		if (IntOpt(args, "min_physiotherapy") is int minPhy) q = q.Where(s => s.Physiotherapy >= minPhy);
		if (IntOpt(args, "min_sports_science") is int minSs) q = q.Where(s => s.SportsScience >= minSs);

		string? cat = Str(args, "specialty")?.ToLowerInvariant();
		q = cat switch
		{
			"scout" => q.OrderByDescending(s => s.JudgingPotential + s.JudgingAbility).ThenByDescending(s => s.CA),
			"physio" => q.OrderByDescending(s => s.Physiotherapy).ThenByDescending(s => s.SportsScience),
			"sports_science" => q.OrderByDescending(s => s.SportsScience).ThenByDescending(s => s.Fitness),
			"gk" => q.OrderByDescending(s => s.Goalkeeping).ThenByDescending(s => s.BestStars),
			"fitness" => q.OrderByDescending(s => s.Fitness).ThenByDescending(s => s.BestStars),
			"attacking" => q.OrderByDescending(s => s.Attacking).ThenByDescending(s => s.BestStars),
			"defending" => q.OrderByDescending(s => s.Defending).ThenByDescending(s => s.BestStars),
			"tactical" => q.OrderByDescending(s => s.Tactical).ThenByDescending(s => s.BestStars),
			"technical" => q.OrderByDescending(s => s.Technical).ThenByDescending(s => s.BestStars),
			"set_pieces" => q.OrderByDescending(s => s.SetPieces).ThenByDescending(s => s.BestStars),
			"youngsters" => q.OrderByDescending(s => s.WorkingWithYoungsters).ThenByDescending(s => s.BestStars),
			_ => q.OrderByDescending(s => s.BestStars).ThenByDescending(s => s.CA)
		};

		int limit = Math.Clamp(IntOpt(args, "limit") ?? 15, 1, 25);
		var rows = q.Take(limit).ToList();
		foreach (StaffRow r in rows) TrackStaff(r);

		var list = rows.Select(s => new
		{
			uid = s.Uid,
			name = s.Name,
			age = s.Age,
			job = s.Job,
			club = string.IsNullOrEmpty(s.Club) ? "Unemployed" : s.Club,
			nation = s.Nation,
			ca = s.CA,
			pa = s.PA,
			best_stars = s.BestStarsText,
			contract_end = s.ContractEnd,
			wage = Money.Format(s.Wage, true),
			attacking = s.Attacking,
			defending = s.Defending,
			technical = s.Technical,
			tactical = s.Tactical,
			fitness = s.Fitness,
			goalkeeping = s.Goalkeeping,
			set_pieces = s.SetPieces,
			youngsters = s.WorkingWithYoungsters,
			determination = s.Determination,
			motivating = s.Motivating,
			man_management = s.ManManagement,
			judging_ca = s.JudgingAbility,
			judging_pa = s.JudgingPotential,
			physiotherapy = s.Physiotherapy,
			sports_science = s.SportsScience
		}).ToList();

		return JsonSerializer.Serialize(new { ok = true, count = list.Count, staff = list });
	}

	private string ToolGetStaffDetails(GameData data, JsonElement args)
	{
		StaffRow s = ResolveStaff(data, args);
		TrackStaff(s);
		EntityDef def = s.IsHuman ? data.HumanDef : data.StaffDef;

		var attributes = new Dictionary<string, Dictionary<string, string>>();
		foreach (FieldDef fd in def.Fields)
		{
			if (fd.GroupKey is "Internal" or "Personal" or "Contract" or "General") continue;
			string val = data.Read(s.Address, def, fd.Name);
			if (string.IsNullOrWhiteSpace(val)) continue;
			string grp = string.IsNullOrWhiteSpace(fd.GroupKey) ? "Attributes" : fd.GroupKey;
			if (!attributes.TryGetValue(grp, out var dict))
			{
				dict = new Dictionary<string, string>();
				attributes[grp] = dict;
			}
			dict[fd.Name] = val;
		}

		var starRatings = StaffStars.Evaluate(s).ToDictionary(c => c.En, c => c.StarsText);

		return JsonSerializer.Serialize(new
		{
			ok = true,
			uid = s.Uid,
			name = s.Name,
			age = s.Age,
			dob = s.DateOfBirth,
			job = s.Job,
			club = string.IsNullOrEmpty(s.Club) ? "Unemployed" : s.Club,
			nation = s.Nation,
			ca = s.CA,
			pa = s.PA,
			wage = Money.Format(s.Wage, true),
			contract_end = s.ContractEnd,
			best_stars = s.BestStarsText,
			coaching_stars = starRatings,
			attributes
		});
	}

	private static StaffRow ResolveStaff(GameData data, JsonElement args)
	{
		if (IntOpt(args, "uid") is int uid && uid > 0)
		{
			StaffRow? byUid = data.Staff.FirstOrDefault(s => s.Uid == (uint)uid);
			if (byUid != null) return byUid;
		}
		string? name = Str(args, "name") ?? Str(args, "query");
		if (!string.IsNullOrWhiteSpace(name))
		{
			string norm = Norm(name);
			StaffRow? exact = data.Staff.FirstOrDefault(s => Norm(s.Name) == norm);
			if (exact != null) return exact;
			StaffRow? partial = data.Staff.Where(s => Norm(s.Name).Contains(norm)).OrderByDescending(s => s.CA).FirstOrDefault();
			if (partial != null) return partial;
		}
		throw new InvalidOperationException("Staff member not found. Provide a valid uid or full name.");
	}

	private string ToolGetClubOverview(GameData data, JsonElement args)
	{
		ClubRow club = ResolveClub(data, args);
		TrackClub(club);
		var squad = data.Squads[club.Address].OrderByDescending(p => p.CA).ToList();
		foreach (PlayerRow p in squad.Take(12)) TrackPlayer(p);

		string ReadClubMoney(string fieldName)
		{
			FieldDef? fd = data.ClubDef.Fields.FirstOrDefault(f => f.Name == fieldName);
			if (fd == null) return "N/A";
			string raw = data.Read(club.Address, data.ClubDef, fieldName);
			return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double gbp)
				? Money.Format(gbp, Money.IsWage(fieldName))
				: raw;
		}

		var deals = ClubSponsors.ReadAll(data, club.Address);
		long sponsorAnnualGbp = deals.Where(d => !d.IsExpired(data.GameDate)).Sum(d => d.PerSeasonGbp);

		var posBreakdown = new[] { "GK", "DC", "DL", "DR", "DM", "MC", "AMC", "AML", "AMR", "ST" }
			.Select(pos =>
			{
				var matching = squad.Where(p => p.Positions.Split(new[] { ',', '/', ' ' }, StringSplitOptions.RemoveEmptyEntries)
					.Any(t => t.Equals(pos, StringComparison.OrdinalIgnoreCase))).ToList();
				return new
				{
					pos,
					count = matching.Count,
					best_ca = matching.Count > 0 ? matching.Max(x => x.CA) : 0,
					top_player = matching.FirstOrDefault()?.Name ?? "None"
				};
			}).ToList();

		var topPlayers = squad.Take(18).Select(p => new
		{
			uid = p.Uid,
			name = p.Name,
			age = p.Age,
			pos = p.Positions,
			ca = p.CA,
			pa = p.PA,
			role = p.RoleDisplay,
			value = Money.Format(p.Value, false),
			contract_end = p.ContractEnd,
			status = Medical.Status(data.Memory, p.Address, data.GameDate)
		}).ToList();

		return JsonSerializer.Serialize(new
		{
			ok = true,
			uid = club.Uid,
			name = club.Name,
			nation = club.Nation,
			league = club.League,
			squad_size = squad.Count,
			average_ca = Math.Round(club.AverageCA, 1),
			balance = ReadClubMoney("Balance"),
			transfer_budget = ReadClubMoney("Transfer Budget"),
			wage_budget = ReadClubMoney("Wage Budget"),
			annual_sponsorship = Money.Format(sponsorAnnualGbp, false),
			active_sponsor_deals = deals.Count(d => !d.IsExpired(data.GameDate)),
			position_depth = posBreakdown,
			top_squad_players = topPlayers
		});
	}

	// =========================================================================
	// WRITE PREVIEWS & EXECUTION
	// =========================================================================
	private PendingWritePreview PreviewEditPlayer(GameData data, AiToolCall call)
	{
		PlayerRow p = ResolvePlayer(data, call.Arguments);
		TrackPlayer(p);
		var details = new List<string>();

		if (call.Arguments.TryGetProperty("fields", out JsonElement fieldsObj) && fieldsObj.ValueKind == JsonValueKind.Object)
		{
			foreach (JsonProperty prop in fieldsObj.EnumerateObject())
			{
				FieldDef fd = ResolvePlayerField(data, prop.Name);
				string cur = data.Read(p.Address, data.PlayerDef, fd.Name);
				string nextVal = prop.Value.ValueKind == JsonValueKind.String ? (prop.Value.GetString() ?? "") : prop.Value.GetRawText();
				details.Add($"{fd.Name}: {cur} → {nextVal}");
			}
		}
		if (Bool(call.Arguments, "heal_injuries")) details.Add("Heal all current injuries");
		if (Bool(call.Arguments, "lift_bans")) details.Add("Lift all current suspensions/bans");
		if (Bool(call.Arguments, "max_cohesion")) details.Add("Team Cohesion → 100");
		if (Bool(call.Arguments, "max_tactics")) details.Add("Tactical Familiarity → 100%");
		if (IntOpt(call.Arguments, "extend_contract_years") is int yrs && yrs > 0)
			details.Add($"Contract Expires → +{yrs} year(s)");

		if (details.Count == 0)
			throw new InvalidOperationException("No player edits were specified.");

		return new PendingWritePreview(call, $"Edit Player: {p.Name} ({p.Club})", details);
	}

	private string ExecuteEditPlayer(GameData data, JsonElement args)
	{
		PlayerRow p = ResolvePlayer(data, args);
		TrackPlayer(p);
		int applied = 0;

		if (args.TryGetProperty("fields", out JsonElement fieldsObj) && fieldsObj.ValueKind == JsonValueKind.Object)
		{
			foreach (JsonProperty prop in fieldsObj.EnumerateObject())
			{
				FieldDef fd = ResolvePlayerField(data, prop.Name);
				string rawInput = prop.Value.ValueKind == JsonValueKind.String ? (prop.Value.GetString() ?? "") : prop.Value.GetRawText();
				WriteEntityFieldSmart(data, p.Address, fd, rawInput, p.Name);
				if (fd.Name == "CA" && int.TryParse(rawInput, out int ca)) p.CA = ca;
				if (fd.Name == "PA" && int.TryParse(rawInput, out int pa)) p.PA = pa;
				applied++;
			}
		}

		if (Bool(args, "heal_injuries") && Medical.Heal(data, p.Address, p.Name)) applied++;
		if (Bool(args, "lift_bans") && Medical.LiftBans(data, p.Address, p.Name)) applied++;
		if (Bool(args, "max_cohesion") && TeamCohesion.MaxPlayerCohesion(data, p.Address, p.ClubAddress, p.Name)) applied++;
		if (Bool(args, "max_tactics") && TeamCohesion.MaxPlayerTacticalFamiliarity(data, p.Address, p.Name) > 0) applied++;

		if (IntOpt(args, "extend_contract_years") is int yrs && yrs > 0)
		{
			FieldDef ce = data.PlayerDef.Fields.First(f => f.Name == "Contract Expires");
			DateTime baseDt = p.ContractDate ?? data.GameDate;
			DateTime nextDt = baseDt.AddYears(Math.Clamp(yrs, 1, 8));
			string txt = nextDt.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
			data.Session.WriteField(p.Address, ce, txt, p.Name);
			p.ContractDate = nextDt;
			p.ContractEnd = Dates.Show(txt);
			applied++;
		}

		return JsonSerializer.Serialize(new { ok = true, player = p.Name, changes_applied = applied });
	}

	private PendingWritePreview PreviewEditTraits(GameData data, AiToolCall call)
	{
		PlayerRow p = ResolvePlayer(data, call.Arguments);
		TrackPlayer(p);
		var details = new List<string>();
		foreach (var t in ResolveTraitList(call.Arguments, "add_traits"))
			details.Add($"+ Add Trait: {t.En}");
		foreach (var t in ResolveTraitList(call.Arguments, "remove_traits"))
			details.Add($"- Remove Trait: {t.En}");
		if (details.Count == 0)
			throw new InvalidOperationException("Specify add_traits or remove_traits.");
		return new PendingWritePreview(call, $"Player Traits: {p.Name}", details);
	}

	private string ExecuteEditTraits(GameData data, JsonElement args)
	{
		PlayerRow p = ResolvePlayer(data, args);
		TrackPlayer(p);
		ulong cur = PlayerTraits.ReadMask(data.Memory, p.Address);
		int changed = 0;

		foreach (var t in ResolveTraitList(args, "add_traits"))
		{
			if ((cur & (1UL << t.Bit)) == 0)
			{
				PlayerTraits.Toggle(data, p.Address, t.Bit, t.En, p.Name);
				cur |= 1UL << t.Bit;
				changed++;
			}
		}
		foreach (var t in ResolveTraitList(args, "remove_traits"))
		{
			if ((cur & (1UL << t.Bit)) != 0)
			{
				PlayerTraits.Toggle(data, p.Address, t.Bit, t.En, p.Name);
				cur &= ~(1UL << t.Bit);
				changed++;
			}
		}
		return JsonSerializer.Serialize(new { ok = true, player = p.Name, traits_changed = changed });
	}

	private PendingWritePreview PreviewSetFreeze(GameData data, AiToolCall call)
	{
		PlayerRow p = ResolvePlayer(data, call.Arguments);
		TrackPlayer(p);
		bool freeze = Bool(call.Arguments, "freeze", defaultVal: true);
		string desc = freeze ? "Freeze all player attributes so they cannot drop" : "Unfreeze player attributes";
		return new PendingWritePreview(call, $"{(freeze ? "Freeze" : "Unfreeze")}: {p.Name}", new[] { desc });
	}

	private string ExecuteSetFreeze(GameData data, JsonElement args)
	{
		PlayerRow p = ResolvePlayer(data, args);
		TrackPlayer(p);
		bool freeze = Bool(args, "freeze", defaultVal: true);
		if (freeze)
		{
			int locked = data.Session.FreezeEntity(p.Address, p.Name, data.PlayerDef, PlayerPage.FreezeGroups);
			return JsonSerializer.Serialize(new { ok = true, player = p.Name, frozen = true, fields_locked = locked });
		}
		data.Session.Freezer.Unfreeze(p.Address);
		return JsonSerializer.Serialize(new { ok = true, player = p.Name, frozen = false });
	}

	private PendingWritePreview PreviewPrepareClub(GameData data, AiToolCall call)
	{
		ClubRow club = ResolveClub(data, call.Arguments);
		TrackClub(club);
		int count = data.Squads[club.Address].Count();
		var details = new List<string>();
		if (Bool(call.Arguments, "heal_and_boost", defaultVal: true))
			details.Add($"Heal injuries, lift bans & max Condition/Sharpness/Morale ({count} players)");
		if (Bool(call.Arguments, "max_cohesion_and_tactics", defaultVal: true))
			details.Add($"Team Cohesion 100 & Tactical Familiarity 100% ({count} players)");
		if (IntOpt(call.Arguments, "extend_contracts_years") is int yrs && yrs > 0)
			details.Add($"Extend all squad contracts by +{yrs} year(s)");
		if (details.Count == 0)
			throw new InvalidOperationException("No squad actions specified.");
		return new PendingWritePreview(call, $"Squad Prep: {club.Name} ({count} players)", details);
	}

	private string ExecutePrepareClub(GameData data, JsonElement args)
	{
		ClubRow club = ResolveClub(data, args);
		TrackClub(club);
		var squad = data.Squads[club.Address].ToList();
		int healed = 0, lifted = 0, boosted = 0, coh = 0, tac = 0, extended = 0;

		if (Bool(args, "heal_and_boost", defaultVal: true))
		{
			string[] maxFields = { "Condition", "Match Sharpness", "Morale", "Contract Happiness" };
			FieldDef? jaded = data.PlayerDef.Fields.FirstOrDefault(f => f.Name == "Jadedness" && f.IsWritable);
			foreach (PlayerRow r in squad)
			{
				if (Medical.Heal(data, r.Address, r.Name)) healed++;
				if (Medical.LiftBans(data, r.Address, r.Name)) lifted++;
				foreach (string fn in maxFields)
				{
					FieldDef? fd = data.PlayerDef.Fields.FirstOrDefault(f => f.Name == fn && f.IsWritable && f.Max.HasValue);
					if (fd != null)
					{
						try { data.Session.WriteField(r.Address, fd, fd.Max!.Value.ToString(CultureInfo.InvariantCulture), r.Name); boosted++; } catch { }
					}
				}
				if (jaded != null)
				{
					try { data.Session.WriteField(r.Address, jaded, "-500", r.Name); } catch { }
				}
			}
		}

		if (Bool(args, "max_cohesion_and_tactics", defaultVal: true))
		{
			(coh, tac) = TeamCohesion.MaxSquad(data, club, squad);
		}

		if (IntOpt(args, "extend_contracts_years") is int yrs && yrs > 0)
		{
			FieldDef ce = data.PlayerDef.Fields.First(f => f.Name == "Contract Expires");
			int clamped = Math.Clamp(yrs, 1, 5);
			foreach (PlayerRow r in squad.Where(x => x.ContractDate != null))
			{
				DateTime nextDt = r.ContractDate!.Value.AddYears(clamped);
				string txt = nextDt.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
				try
				{
					data.Session.WriteField(r.Address, ce, txt, r.Name);
					r.ContractDate = nextDt;
					r.ContractEnd = Dates.Show(txt);
					extended++;
				}
				catch { }
			}
		}

		return JsonSerializer.Serialize(new
		{
			ok = true,
			club = club.Name,
			squad_count = squad.Count,
			healed,
			bans_lifted = lifted,
			cohesion_maxed = coh,
			tactics_maxed = tac,
			contracts_extended = extended
		});
	}

	private PendingWritePreview PreviewEditClub(GameData data, AiToolCall call)
	{
		ClubRow club = ResolveClub(data, call.Arguments);
		TrackClub(club);
		var details = new List<string>();
		string cur = AppSettings.Current.Currency;
		if (NumOpt(call.Arguments, "balance_m") is double balM) details.Add($"Balance → {balM:0.##}M {cur}");
		if (NumOpt(call.Arguments, "transfer_budget_m") is double tbM) details.Add($"Transfer Budget → {tbM:0.##}M {cur}");
		if (NumOpt(call.Arguments, "wage_budget_m") is double wbM) details.Add($"Wage Budget → {wbM:0.##}M {cur}");
		if (Bool(call.Arguments, "max_facilities")) details.Add("All Club Facilities (Training, Youth, Academy, Recruitment) → 20");
		if (Bool(call.Arguments, "add_mega_sponsor")) details.Add($"Add 5-year Mega Sponsor (+50M {cur}/yr)");
		if (Bool(call.Arguments, "double_sponsors")) details.Add("Double all active sponsorship deals (2x)");
		if (details.Count == 0)
			throw new InvalidOperationException("No club edits specified.");
		return new PendingWritePreview(call, $"Edit Club: {club.Name}", details);
	}

	private string ExecuteEditClub(GameData data, JsonElement args)
	{
		ClubRow club = ResolveClub(data, args);
		TrackClub(club);
		int applied = 0;

		void SetMoneyM(string fieldName, double? millions)
		{
			if (millions == null) return;
			FieldDef? fd = data.ClubDef.Fields.FirstOrDefault(f => f.Name == fieldName && f.IsWritable);
			if (fd == null) return;
			bool isWage = Money.IsWage(fieldName);
			long gbp = (long)Math.Round(Money.FromDisplay(millions.Value * 1_000_000.0, isWage));
			data.Session.WriteField(club.Address, fd, gbp.ToString(CultureInfo.InvariantCulture), club.Name);
			applied++;
		}

		SetMoneyM("Balance", NumOpt(args, "balance_m"));
		SetMoneyM("Transfer Budget", NumOpt(args, "transfer_budget_m"));
		SetMoneyM("Wage Budget", NumOpt(args, "wage_budget_m"));

		if (Bool(args, "max_facilities"))
		{
			foreach (FieldDef fd in data.ClubDef.Fields.Where(f => f.IsWritable && f.Min == 1 && f.Max == 20))
			{
				try { data.Session.WriteField(club.Address, fd, "20", club.Name); applied++; } catch { }
			}
		}

		if (Bool(args, "add_mega_sponsor"))
		{
			var deals = ClubSponsors.ReadAll(data, club.Address);
			if (deals.Count > 0)
			{
				var target = deals.FirstOrDefault(d => d.IsExpired(data.GameDate)) ?? deals.OrderBy(d => d.PerSeasonGbp).First();
				long addGbp = (long)Math.Round(Money.FromDisplay(50_000_000, false));
				DateTime endDt = new DateTime(data.GameDate.Year + 5, 6, 30);
				ClubSponsors.UpdateDeal(data, target, target.PerSeasonGbp + addGbp, endDt, 0, target.Kind == 0 ? (byte)4 : target.Kind, club.Name);
				applied++;
			}
		}

		if (Bool(args, "double_sponsors"))
		{
			var deals = ClubSponsors.ReadAll(data, club.Address);
			foreach (var d in deals)
			{
				DateTime endDt = d.EndDate is { } ed && ed > data.GameDate ? ed : new DateTime(data.GameDate.Year + 3, 6, 30);
				ClubSponsors.UpdateDeal(data, d, Math.Max(d.PerSeasonGbp * 2L, 1_000_000L), endDt, d.RelegationCut, d.Kind, club.Name);
				applied++;
			}
		}

		return JsonSerializer.Serialize(new { ok = true, club = club.Name, changes_applied = applied });
	}

	private PendingWritePreview PreviewTransferPlayer(GameData data, AiToolCall call)
	{
		PlayerRow p = ResolvePlayer(data, call.Arguments);
		TrackPlayer(p);
		bool release = Bool(call.Arguments, "release_to_free_agent");
		ulong targetClubAddr = 0;
		if (!release)
		{
			ClubRow dst = ResolveClub(data, call.Arguments, "to_club");
			TrackClub(dst);
			targetClubAddr = dst.Address;
		}
		long feeGbp = 0;
		if (NumOpt(call.Arguments, "fee_m") is double feeM && feeM > 0)
			feeGbp = (long)Math.Round(Money.FromDisplay(feeM * 1_000_000.0, false));

		MovePlan plan = Transfers.Plan(data, p.Address, targetClubAddr, feeGbp);
		return new PendingWritePreview(call, plan.Summary, plan.Steps);
	}

	private string ExecuteTransferPlayer(GameData data, JsonElement args)
	{
		PlayerRow p = ResolvePlayer(data, args);
		TrackPlayer(p);
		bool release = Bool(args, "release_to_free_agent");
		ClubRow? dst = null;
		ulong targetClubAddr = 0;
		if (!release)
		{
			dst = ResolveClub(data, args, "to_club");
			TrackClub(dst);
			targetClubAddr = dst.Address;
		}
		long feeGbp = 0;
		if (NumOpt(args, "fee_m") is double feeM && feeM > 0)
			feeGbp = (long)Math.Round(Money.FromDisplay(feeM * 1_000_000.0, false));

		MovePlan plan = Transfers.Plan(data, p.Address, targetClubAddr, feeGbp);
		GameWrite.Apply(data, plan.Summary, plan.Writes);

		p.ClubAddress = plan.NewClub;
		p.TeamAddress = plan.NewTeam;
		p.Club = dst?.Name ?? "";
		p.ClubUid = dst?.Uid ?? 0;

		return JsonSerializer.Serialize(new { ok = true, summary = plan.Summary });
	}

	// =========================================================================
	// ENTITY & FIELD RESOLUTION HELPERS
	// =========================================================================
	private static List<(int Bit, string Tr, string En)> ResolveTraitList(JsonElement args, string propName)
	{
		var res = new List<(int Bit, string Tr, string En)>();
		if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(propName, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
			return res;
		foreach (JsonElement item in arr.EnumerateArray())
		{
			if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int bitIdx))
			{
				var hit = PlayerTraits.All.FirstOrDefault(t => t.Bit == bitIdx);
				if (hit.En != null) res.Add(hit);
			}
			else if (item.ValueKind == JsonValueKind.String)
			{
				string norm = Norm(item.GetString());
				var hit = PlayerTraits.All.FirstOrDefault(t => Norm(t.En).Contains(norm) || Norm(t.Tr).Contains(norm));
				if (hit.En != null) res.Add(hit);
			}
		}
		return res;
	}

	private static PlayerRow ResolvePlayerByKey(GameData data, JsonElement args, string nameKey, string uidKey)
	{
		if (IntOpt(args, uidKey) is int uid && uid > 0)
		{
			PlayerRow? byUid = data.Players.FirstOrDefault(p => p.Uid == (uint)uid);
			if (byUid != null) return byUid;
		}
		string? name = Str(args, nameKey);
		if (!string.IsNullOrWhiteSpace(name))
		{
			if (uint.TryParse(name.Trim(), out uint parsedUid))
			{
				PlayerRow? byUid = data.Players.FirstOrDefault(p => p.Uid == parsedUid);
				if (byUid != null) return byUid;
			}
			string norm = Norm(name);
			PlayerRow? exact = data.Players.Where(p => Norm(p.Name) == norm).OrderByDescending(p => p.CA).FirstOrDefault();
			if (exact != null) return exact;
			PlayerRow? partial = data.Players.Where(p => Norm(p.Name).Contains(norm)).OrderByDescending(p => p.CA).FirstOrDefault();
			if (partial != null) return partial;
		}
		throw new InvalidOperationException($"Player not found for '{nameKey}'.");
	}

	private static PlayerRow ResolvePlayer(GameData data, JsonElement args)
	{
		if (IntOpt(args, "uid") is int uid && uid > 0)
		{
			PlayerRow? byUid = data.Players.FirstOrDefault(p => p.Uid == (uint)uid);
			if (byUid != null) return byUid;
		}
		string? name = Str(args, "player") ?? Str(args, "name") ?? Str(args, "query");
		if (!string.IsNullOrWhiteSpace(name))
		{
			if (uint.TryParse(name.Trim(), out uint parsedUid))
			{
				PlayerRow? byUid = data.Players.FirstOrDefault(p => p.Uid == parsedUid);
				if (byUid != null) return byUid;
			}
			string norm = Norm(name);
			PlayerRow? exact = data.Players.Where(p => Norm(p.Name) == norm).OrderByDescending(p => p.CA).FirstOrDefault();
			if (exact != null) return exact;
			PlayerRow? partial = data.Players.Where(p => Norm(p.Name).Contains(norm)).OrderByDescending(p => p.CA).FirstOrDefault();
			if (partial != null) return partial;
		}
		throw new InvalidOperationException("Player not found. Search first with search_players to get the exact uid.");
	}

	private static ClubRow ResolveClub(GameData data, JsonElement args, string key = "club")
	{
		if (IntOpt(args, "club_uid") is int cuid && cuid > 0)
		{
			ClubRow? byUid = data.Clubs.FirstOrDefault(c => c.Uid == (uint)cuid);
			if (byUid != null) return byUid;
		}
		string? name = Str(args, key) ?? Str(args, "name");
		if (!string.IsNullOrWhiteSpace(name))
		{
			if (uint.TryParse(name.Trim(), out uint parsedUid))
			{
				ClubRow? byUid = data.Clubs.FirstOrDefault(c => c.Uid == parsedUid);
				if (byUid != null) return byUid;
			}
			string norm = Norm(name);
			ClubRow? exact = data.Clubs.Where(c => Norm(c.Name) == norm || Norm(c.FullName) == norm).OrderByDescending(c => c.BestCA).FirstOrDefault();
			if (exact != null) return exact;
			ClubRow? partial = data.Clubs.Where(c => Norm(c.Name).Contains(norm) || Norm(c.FullName).Contains(norm)).OrderByDescending(c => c.BestCA).FirstOrDefault();
			if (partial != null) return partial;
		}
		throw new InvalidOperationException($"Club not found for '{key}'.");
	}

	private static FieldDef ResolvePlayerField(GameData data, string inputName)
	{
		string norm = Norm(inputName).Replace("_", "").Replace(" ", "");
		FieldDef? match = data.PlayerDef.Fields.FirstOrDefault(f =>
			f.IsWritable &&
			f.GroupKey != "Internal" &&
			Norm(f.Name).Replace("_", "").Replace(" ", "") == norm);
		if (match != null) return match;
		throw new InvalidOperationException($"Editable player field '{inputName}' not found (use standard FM names like CA, PA, Pace, Acceleration, Finishing, Passing, Dribbling, Determination, Professionalism, Morale).");
	}

	private static void WriteEntityFieldSmart(GameData data, ulong addr, FieldDef origDef, string rawText, string label)
	{
		bool isMoney = origDef.Format == FieldFormat.Money && origDef.Currency == "£";
		string toWrite = rawText.Trim();
		if (isMoney && double.TryParse(toWrite, NumberStyles.Float, CultureInfo.InvariantCulture, out double dispVal))
		{
			toWrite = Math.Round(Money.FromDisplay(dispVal, Money.IsWage(origDef.Name))).ToString(CultureInfo.InvariantCulture);
		}
		else if (origDef.Type == FieldType.DayYear)
		{
			toWrite = Dates.ToGame(toWrite) ?? toWrite;
		}
		data.Session.WriteField(addr, origDef, toWrite, label);
	}

	private static HashSet<string> ResolveNationNames(GameData data, string rawNation)
	{
		var set = new HashSet<string>(StringComparer.Ordinal);
		string norm = Norm(rawNation.Trim());
		if (norm.Length > 0) set.Add(norm);

		string? code = norm switch
		{
			"turkey" or "turkiye" or "turkish" or "turk" or "tur" => "TUR",
			"england" or "english" or "uk" or "eng" => "ENG",
			"germany" or "german" or "deutschland" or "ger" or "deu" => "GER",
			"spain" or "spanish" or "espana" or "esp" => "ESP",
			"france" or "french" or "fra" => "FRA",
			"italy" or "italian" or "italia" or "ita" => "ITA",
			"brazil" or "brazilian" or "brasil" or "bra" => "BRA",
			"argentina" or "argentinian" or "arg" => "ARG",
			"portugal" or "portuguese" or "por" => "POR",
			"netherlands" or "dutch" or "holland" or "ned" or "nld" => "NED",
			"belgium" or "belgian" or "bel" => "BEL",
			"japan" or "japanese" or "jpn" => "JPN",
			"southkorea" or "korea" or "korean" or "kor" => "KOR",
			"poland" or "polish" or "pol" => "POL",
			"russia" or "russian" or "rus" => "RUS",
			"croatia" or "croatian" or "cro" => "CRO",
			"serbia" or "serbian" or "srb" => "SRB",
			"denmark" or "danish" or "den" => "DEN",
			"sweden" or "swedish" or "swe" => "SWE",
			"norway" or "norwegian" or "nor" => "NOR",
			"colombia" or "colombian" or "col" => "COL",
			"uruguay" or "uruguayan" or "uru" => "URU",
			_ => rawNation.Trim().Length == 3 ? rawNation.Trim().ToUpperInvariant() : null
		};

		if (code != null)
		{
			foreach (NationRow n in data.Nations.Where(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)))
			{
				string localized = Norm(n.Name);
				if (localized.Length > 0) set.Add(localized);
			}
		}
		return set;
	}

	private static string Norm(string? s)
	{
		if (string.IsNullOrEmpty(s)) return "";
		string formD = s.Normalize(NormalizationForm.FormD);
		var sb = new StringBuilder(formD.Length);
		foreach (char ch in formD)
		{
			UnicodeCategory uc = CharUnicodeInfo.GetUnicodeCategory(ch);
			if (uc != UnicodeCategory.NonSpacingMark)
				sb.Append(ch == 'ı' || ch == 'İ' ? 'i' : char.ToLowerInvariant(ch));
		}
		return sb.ToString();
	}

	private static string? Str(JsonElement obj, string key) =>
		obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out JsonElement e) && e.ValueKind == JsonValueKind.String
			? e.GetString()
			: null;

	private static int? IntOpt(JsonElement obj, string key)
	{
		if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out JsonElement e)) return null;
		if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int v)) return v;
		if (e.ValueKind == JsonValueKind.String && int.TryParse(e.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sv)) return sv;
		return null;
	}

	private static double? NumOpt(JsonElement obj, string key)
	{
		if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out JsonElement e)) return null;
		if (e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out double v)) return v;
		if (e.ValueKind == JsonValueKind.String && double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sv)) return sv;
		return null;
	}

	private static bool Bool(JsonElement obj, string key, bool defaultVal = false)
	{
		if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out JsonElement e)) return defaultVal;
		return e.ValueKind switch
		{
			JsonValueKind.True => true,
			JsonValueKind.False => false,
			JsonValueKind.String => bool.TryParse(e.GetString(), out bool b) ? b : defaultVal,
			_ => defaultVal
		};
	}

	private static IReadOnlyList<AiToolDef> BuildTools() => new[]
	{
		MakeTool("search_players",
			"Search live FM27 players with rich Genie Scout filters (position, age, CA/PA, PR %, value, regen, hidden attributes).",
			isWrite: false,
			"""
			{
			  "type": "object",
			  "properties": {
			    "query": { "type": "string", "description": "Player name or UID" },
			    "club": { "type": "string", "description": "Club name filter" },
			    "nation": { "type": "string", "description": "Nationality name or 3-letter FIFA code (e.g. TUR, BRA, ENG)" },
			    "position": { "type": "string", "description": "Position code: GK, DC, DL, DR, WBL, WBR, DM, MC, ML, MR, AMC, AML, AMR, ST" },
			    "min_age": { "type": "integer" },
			    "max_age": { "type": "integer" },
			    "min_ca": { "type": "integer" },
			    "max_ca": { "type": "integer" },
			    "min_pa": { "type": "integer" },
			    "min_pr": { "type": "number", "description": "Minimum Potential Rating % (0-100)" },
			    "max_value_m": { "type": "number", "description": "Maximum market value in millions (user's currency)" },
			    "max_asking_m": { "type": "number", "description": "Maximum asking price in millions" },
			    "min_pace": { "type": "integer" },
			    "min_finishing": { "type": "integer" },
			    "min_passing": { "type": "integer" },
			    "min_professionalism": { "type": "integer" },
			    "regen_only": { "type": "boolean" },
			    "free_only": { "type": "boolean" },
			    "both_feet": { "type": "boolean" },
			    "expiring_within_months": { "type": "integer" },
			    "sort_by": { "type": "string", "description": "pa, ca, pr, growth, rating, or value_asc" },
			    "limit": { "type": "integer", "description": "Max rows (1-30)" }
			  }
			}
			"""),
		MakeTool("get_player_details",
			"Read a player's full live profile including all 1-20 technical, mental, physical, hidden attributes, traits, contract, cohesion, freeze state, and injury status.",
			isWrite: false,
			"""
			{
			  "type": "object",
			  "properties": {
			    "uid": { "type": "integer", "description": "Player UID (preferred)" },
			    "player": { "type": "string", "description": "Player name if UID unknown" }
			  }
			}
			"""),
		MakeTool("compare_players",
			"Compare two players side-by-side across all 1-20 technical, mental, physical, hidden attributes, traits, contract, value, and PR %.",
			isWrite: false,
			"""
			{
			  "type": "object",
			  "properties": {
			    "player_a": { "type": "string", "description": "First player name or UID" },
			    "uid_a": { "type": "integer" },
			    "player_b": { "type": "string", "description": "Second player name or UID" },
			    "uid_b": { "type": "integer" }
			  },
			  "required": ["player_a", "player_b"]
			}
			"""),
		MakeTool("search_staff",
			"Search coaches, scouts, physios, sports scientists, and analysts with real 0.5-5.0 star ratings and full coaching/scouting/medical attribute filters.",
			isWrite: false,
			"""
			{
			  "type": "object",
			  "properties": {
			    "query": { "type": "string", "description": "Staff name or UID" },
			    "club": { "type": "string", "description": "Club name filter" },
			    "nation": { "type": "string", "description": "Nationality name or 3-letter FIFA code" },
			    "job": { "type": "string", "description": "Job title filter (e.g. Coach, Scout, Physio)" },
			    "specialty": { "type": "string", "description": "Sort by: coach, attacking, defending, tactical, technical, fitness, gk, set_pieces, youngsters, scout, physio, sports_science" },
			    "min_stars": { "type": "number", "description": "Minimum coaching star rating (0.5 to 5.0)" },
			    "min_attacking": { "type": "integer" },
			    "min_defending": { "type": "integer" },
			    "min_fitness": { "type": "integer" },
			    "min_goalkeeping": { "type": "integer" },
			    "min_tactical": { "type": "integer" },
			    "min_technical": { "type": "integer" },
			    "min_set_pieces": { "type": "integer" },
			    "min_youngsters": { "type": "integer" },
			    "min_determination": { "type": "integer" },
			    "min_motivating": { "type": "integer" },
			    "min_man_management": { "type": "integer" },
			    "min_judging_ability": { "type": "integer" },
			    "min_judging_potential": { "type": "integer" },
			    "min_physiotherapy": { "type": "integer" },
			    "min_sports_science": { "type": "integer" },
			    "free_only": { "type": "boolean" },
			    "hide_managers": { "type": "boolean" },
			    "max_age": { "type": "integer" },
			    "limit": { "type": "integer" }
			  }
			}
			"""),
		MakeTool("get_staff_details",
			"Read a staff member's complete live profile: all 1-20 coaching, goalkeeping, set pieces, mental, discipline, motivation, youngsters, scouting, medical/physio, sports science & data analysis attributes, all 9 training category star ratings, contract end date, and wage.",
			isWrite: false,
			"""
			{
			  "type": "object",
			  "properties": {
			    "uid": { "type": "integer", "description": "Staff unique ID" },
			    "name": { "type": "string", "description": "Staff full name" }
			  }
			}
			"""),
		MakeTool("get_club_overview",
			"Inspect a club's live finances, budgets, sponsorships, position depth, and top squad players.",
			isWrite: false,
			"""
			{
			  "type": "object",
			  "properties": {
			    "club": { "type": "string", "description": "Club name or UID" },
			    "club_uid": { "type": "integer" }
			  },
			  "required": ["club"]
			}
			"""),
		MakeTool("edit_player",
			"Edit a player's live attributes (CA, PA, 1-20 stats), heal injuries, lift bans, max cohesion/tactics, or extend contract.",
			isWrite: true,
			"""
			{
			  "type": "object",
			  "properties": {
			    "uid": { "type": "integer", "description": "Player UID" },
			    "player": { "type": "string", "description": "Player name" },
			    "fields": { "type": "object", "description": "Key-value map of FM field names to new values, e.g. {\"CA\": 165, \"PA\": 185, \"Finishing\": 18, \"Pace\": 17}" },
			    "heal_injuries": { "type": "boolean" },
			    "lift_bans": { "type": "boolean" },
			    "max_cohesion": { "type": "boolean" },
			    "max_tactics": { "type": "boolean" },
			    "extend_contract_years": { "type": "integer" }
			  }
			}
			"""),
		MakeTool("edit_player_traits",
			"Add or remove player preferred moves (traits), e.g. 'Places shots', 'Tries killer balls often', 'Cuts inside from wing', 'Dictates tempo'.",
			isWrite: true,
			"""
			{
			  "type": "object",
			  "properties": {
			    "uid": { "type": "integer" },
			    "player": { "type": "string" },
			    "add_traits": { "type": "array", "items": { "type": "string" } },
			    "remove_traits": { "type": "array", "items": { "type": "string" } }
			  }
			}
			"""),
		MakeTool("set_player_freeze",
			"Freeze or unfreeze a player's attributes so the game cannot lower them.",
			isWrite: true,
			"""
			{
			  "type": "object",
			  "properties": {
			    "uid": { "type": "integer" },
			    "player": { "type": "string" },
			    "freeze": { "type": "boolean", "description": "true to freeze, false to unfreeze" }
			  }
			}
			"""),
		MakeTool("prepare_club_matchday",
			"Heal injuries, lift bans, max fitness/morale, max team cohesion & tactical familiarity (100%), or bulk-extend contracts for a whole club squad.",
			isWrite: true,
			"""
			{
			  "type": "object",
			  "properties": {
			    "club": { "type": "string", "description": "Club name" },
			    "club_uid": { "type": "integer" },
			    "heal_and_boost": { "type": "boolean" },
			    "max_cohesion_and_tactics": { "type": "boolean" },
			    "extend_contracts_years": { "type": "integer" }
			  },
			  "required": ["club"]
			}
			"""),
		MakeTool("edit_club",
			"Edit a club's Balance, Transfer Budget, Wage Budget (in millions), max all facilities to 20, add a +50M/yr Mega Sponsor, or double sponsors.",
			isWrite: true,
			"""
			{
			  "type": "object",
			  "properties": {
			    "club": { "type": "string", "description": "Club name" },
			    "club_uid": { "type": "integer" },
			    "balance_m": { "type": "number", "description": "New balance in millions" },
			    "transfer_budget_m": { "type": "number", "description": "New transfer budget in millions" },
			    "wage_budget_m": { "type": "number", "description": "New wage budget in millions" },
			    "max_facilities": { "type": "boolean" },
			    "add_mega_sponsor": { "type": "boolean" },
			    "double_sponsors": { "type": "boolean" }
			  },
			  "required": ["club"]
			}
			"""),
		MakeTool("transfer_player",
			"Transfer a player (or sign a free agent) to a destination club, or release him to free agency.",
			isWrite: true,
			"""
			{
			  "type": "object",
			  "properties": {
			    "uid": { "type": "integer", "description": "Player UID" },
			    "player": { "type": "string", "description": "Player name" },
			    "to_club": { "type": "string", "description": "Destination club name" },
			    "fee_m": { "type": "number", "description": "Optional transfer fee in millions (default 0)" },
			    "release_to_free_agent": { "type": "boolean" }
			  }
			}
			""")
	};

	private static AiToolDef MakeTool(string name, string description, bool isWrite, string schemaJson)
	{
		using JsonDocument doc = JsonDocument.Parse(schemaJson);
		return new AiToolDef(name, description, doc.RootElement.Clone(), isWrite);
	}
}
