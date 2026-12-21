using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace US13.Systems.GameModes
{
	[Serializable]
	public sealed class RestaurantRules
	{
		public int StartingCash = 5000, Goal = 100000;
		public int ServiceReward = 1, FastReward = 1, TimeoutPenalty = 3;
		public float Bonus = 0.3f, MinSpend = 1, MaxSpend = 1.5f;
		public int TierSeconds = 1800, PatienceFloor = 90, MaxVisitors = 36;
		public int[] Intervals = { 100, 85, 70, 55, 45 };
		public int[] Patience = { 300, 255, 210, 165, 120 };
		public int[] Minimum = { 1, 2, 2, 3, 4 }, Maximum = { 2, 3, 4, 5, 6 };
		[Range(0, 1)] public float StopChance = 0.8f;

		public int WaitSeconds(int tier) => tier < Patience.Length ? Patience[tier] :
			Math.Max(PatienceFloor, Patience.Last() - 15 * (tier - Patience.Length + 1));

		public double Limit(int reference, int reputation, double spend) => reference * (1 + reputation / 100d) * spend;

		public int Acceptance(int reference, int reputation, int price)
		{
			double low = Limit(reference, reputation, MinSpend), high = Limit(reference, reputation, MaxSpend);
			if (price <= low) return 100;
			if (price >= high) return 0;
			return (int)Math.Round(100 * (high - price) / (high - low));
		}
	}

	// Each quote belongs to one visit. Menu edits never change a pending sale.
	public sealed class RestaurantOrder
	{
		public readonly int Dish, Price, Duration;
		public readonly double Deadline;
		public bool Resolved { get; private set; }
		public bool Accepted { get; private set; }
		public bool HandFed { get; private set; }

		public void Cancel() => Resolved = true;

		public bool Accept(double now)
		{
			if (Accepted || Resolved || now >= Deadline) return false;
			Accepted = true;
			return true;
		}

		public bool RecordFeeding(double now)
		{
			if (!Accepted || HandFed || Resolved || now >= Deadline) return false;
			HandFed = true;
			return true;
		}

		public RestaurantOrder(int dish, int price, int duration, double now)
		{
			Dish = dish;
			Price = price;
			Duration = duration;
			Deadline = now + duration;
		}

		public bool Resolve(double now, bool served)
		{
			if (Resolved || (served && !Accepted) || served != (now < Deadline)) return false;
			Resolved = true;
			return true;
		}
	}

	public sealed class RestaurantLedger
	{
		private readonly RestaurantRules rules;
		private readonly Dictionary<int, int> sales = new();
		private static readonly string[] Ranks = { "Unknown", "Local Favourite", "Well Established",
			"Highly Rated", "Sector Famous", "Galactic Renown" };
		public long Cash { get; private set; }
		public int Reputation { get; private set; }
		public int Peak { get; private set; }
		public int Served { get; private set; }
		public int Missed { get; private set; }
		public int Walkouts { get; private set; }
		public long Revenue { get; private set; }
		public long Bonuses { get; private set; }
		public long Spent { get; private set; }
		public double OpenSeconds { get; private set; }
		public bool Open { get; private set; }
		public int Tier => (int)(OpenSeconds / rules.TierSeconds);
		public string Standing => Ranks[Reputation / 20];
		public int Favourite => sales.Count == 0 ? -1 : sales.OrderByDescending(pair => pair.Value).First().Key;
		public bool Won => Cash >= rules.Goal;
		public bool Finished => Won || Cash <= 0;

		public RestaurantLedger(RestaurantRules rules)
		{
			this.rules = rules;
			Cash = rules.StartingCash;
		}

		public void SetOpen(bool open) => Open = open;
		public void Tick(double seconds) { if (Open && !Finished && seconds > 0) OpenSeconds += seconds; }
		public void WalkAway() => Walkouts++;
		public bool Purchase(int cost)
		{
			if (Finished || cost <= 0 || cost > Cash) return false;
			Cash -= cost;
			Spent += cost;
			return true;
		}

		public void Refund(int cost)
		{
			if (Finished || cost <= 0 || cost > Spent) return;
			Spent -= cost;
			Cash += cost;
		}

		public void Deposit(long amount)
		{
			if (!Finished && amount > 0 && amount <= long.MaxValue - Cash) Cash += amount;
		}

		public int Tip(RestaurantOrder order, double now) =>
			(int)Math.Round(order.Price * (double)rules.Bonus * Math.Clamp((order.Deadline - now) / order.Duration, 0, 1)) +
			(order.HandFed ? Math.Max(1, order.Price / 10) : 0);

		public bool Complete(RestaurantOrder order, double now, bool served)
		{
			if (Finished || !order.Resolve(now, served)) return false;
			if (!served)
			{
				Missed++;
				Reputation = Math.Max(0, Reputation - rules.TimeoutPenalty);
				return true;
			}
			int bonus = Tip(order, now);
			Revenue += (long)order.Price + bonus;
			Bonuses += bonus;
			Served++;
			sales.TryGetValue(order.Dish, out int count);
			sales[order.Dish] = count + 1;
			bool fast = order.Deadline - now >= order.Duration * 0.5;
			Reputation = Math.Min(100, Reputation + rules.ServiceReward + (fast ? rules.FastReward : 0));
			Peak = Math.Max(Peak, Reputation);
			return true;
		}
	}
}
