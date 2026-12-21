using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;
using US13.Core.Chat;
using US13.Core.Input_System.InteractionV2;
using US13.Core.Input_System.InteractionV2.Interactions;
using US13.Core.Lifecycle;
using US13.Items;
using US13.Core.Physics;
using US13.Objects.Furniture;
using US13.Systems.Inventory;
using US13.Items.Food;
using US13.Items.Traits;
using US13.Managers;
using US13.Managers.MatrixManager;
using US13.Messages.Client.Interaction;
using US13.Player;
using StationInventory = US13.Systems.Inventory.Inventory;
using US13.Tilemaps.Utils;
using Util;
using Random = UnityEngine.Random;

namespace US13.Systems.GameModes
{
	// Server-only round state. Never mutate shared recipe or occupation assets.
	public sealed class RestaurantManager : MonoBehaviour
	{
		public static RestaurantManager Current { get; private set; }
		internal SpaceRestaurant Mode { get; private set; }
		internal RestaurantLedger Ledger { get; private set; }
		internal MatrixInfo Station { get; private set; }
		internal readonly List<RestaurantVisitor> Visitors = new();
		internal readonly Queue<SpaceRestaurant.Supply> Deliveries = new();
		internal readonly List<RestaurantVisitor> Line = new();
		internal RestaurantLayout Layout { get; private set; }
		private int nextGuest;
		private static readonly string[] GivenNames = { "Mira", "Sol", "Tariq", "Ada", "Noor", "Juno", "Ivo", "Vera", "Kai", "Una", "Remy", "Zara" };
		private static readonly string[] Surnames = { "Reed", "Park", "Vega", "Chen", "Bell", "Shaw", "Ford", "Aziz", "Ito", "Singh", "Roy", "Cruz" };
		internal string NextName()
		{
			string name;
			do
			{
				int id = nextGuest++;
				name = $"{GivenNames[id % GivenNames.Length]} {Surnames[id / GivenNames.Length % Surnames.Length]}";
			} while (Visitors.Any(v => v.Body != null && v.Name == name));
			return name;
		}

		internal bool IsCashier(PlayerScript player) => Staff(player) &&
			Vector3.Distance(player.gameObject.AssumedWorldPosServer(), World(Layout.CashierCell)) < 2;

		internal bool HasTable(Vector3Int cell) => Station.MetaTileMap.GetTile(cell, LayerType.Tables) != null;

		internal BuckleInteract EmptyChair(Vector3Int cell) => Station.Matrix.Get<BuckleInteract>(cell, true)
			.FirstOrDefault(c => !c.forceLayingDown && c.TryGetComponent<UniversalObjectPhysics>(out var physics) &&
				physics.ObjectIsBuckling == null);

		internal int FindFreeSeat()
		{
			foreach (var pair in Layout.Seating.Plan.Markers)
			{
				var marker = pair.Value;
				if (Visitors.Any(v => v.TableNumber == pair.Key)) continue;
				if (HasTable(marker.Table) && EmptyChair(marker.Seat) != null) return pair.Key;
			}
			return 0;
		}

		private readonly List<Mind> crew = new();
		// Opposite chairs can share a serving tile. A despawn may finish after both visitors tick.
		private readonly HashSet<Pickupable> mealsTakenThisTick = new();
		private readonly Dictionary<GameObject, int> cash = new();
		private readonly Dictionary<int, GameObject> denominations = new();
		private static readonly int[] Bills = { 1000, 500, 200, 100, 50, 20, 10, 1 };
		private RestaurantTraffic traffic;
		private bool[] listed;
		private int[] prices;
		private double lastTick;
		private bool running;
		private string outcome = "Service interrupted";
		internal static double Now => Time.timeAsDouble;
		internal Vector3 World(Vector3Int position) => position.ToWorld(Station.Matrix);
		internal static void Announce(string text, bool chime = false) =>
			CentComm.MakeAnnouncement("[Space Restaurant] {0}", text, chime ? CentComm.UpdateSound.Notice : CentComm.UpdateSound.NoSound);

		internal void Initialize(SpaceRestaurant mode)
		{
			Current = this;
			Mode = mode;
			Station = MatrixManager.MainStationMatrix;
			Ledger = new RestaurantLedger(mode.Rules);
			prices = mode.Dishes.Select(d => d.ReferencePrice).ToArray();
			listed = mode.Dishes.Select(d => d.Starter && ValidDish(d)).ToArray();
			foreach (int bill in Bills)
			{
				var prefab = Spawn.GetPrefabByName(bill == 1 ? "SpaceCash" : $"SpaceCash{bill}");
				if (prefab == null) continue;
				cash.Add(prefab, bill);
				denominations.Add(bill, prefab);
			}
			PlayerSpawn.OnNewMindSpawnEvent += Register;
			RequestExamineMessage.ServerExamining += ExamineStation;
		}

		private static bool ValidDish(RestaurantDish d) => d.Recipe != null && d.Food != null &&
			d.Food.TryGetComponent<Edible>(out _) && d.ReferencePrice > 0;

		private void Register(Mind mind)
		{
			if (mind != null && mind.occupation == Mode.Crew && !crew.Contains(mind)) crew.Add(mind);
		}

		private string startupError;
		private double retryAt;

		internal void Begin()
		{
			Station = MatrixManager.MainStationMatrix;
			try
			{
				Layout = new RestaurantLayout(Station);
				traffic = new RestaurantTraffic(this);
			}
			catch (Exception error)
			{
				if (startupError != error.Message)
				{
					Debug.LogException(error);
					Announce($"Service is waiting for the map. {error.Message}");
					startupError = error.Message;
				}
				retryAt = Now + 5;
				return;
			}
			startupError = null;
			lastTick = Now;
			running = true;
			Announce($"Closed for prep. Bank {Mode.Rules.Goal:N0} credits to win. Use the office NtOS terminal and enter diner help. " +
				"Take the cashier ticket, then place the dish on the numbered table. Collect the cash from the table and use it on the console to bank it.");
		}

		private void Update()
		{
			if (!running)
			{
				if (startupError != null && Now >= retryAt) Begin();
				return;
			}
			if (Now - lastTick < 0.25) return;
			Layout.Seating.RefreshIfDue();
			int tier = Ledger.Tier;
			Ledger.Tick(Now - lastTick);
			lastTick = Now;
			int alive = crew.Count(m => m != null && m.Body != null && m.Body.playerHealth != null && !m.Body.playerHealth.IsDead);
			if (CheckEnd(crew.Count > 0 && alive == 0)) return;
			if (tier != Ledger.Tier) Announce($"Rush level {Ledger.Tier + 1}. New guests will wait {Mode.Rules.WaitSeconds(Ledger.Tier)} seconds.", true);
			traffic.Tick(Math.Max(1, alive));
			mealsTakenThisTick.Clear();
			for (int i = Visitors.Count - 1; i >= 0; i--)
				if (Visitors[i].Tick()) Visitors.RemoveAt(i);
		}

		private bool CheckEnd(bool dead = false)
		{
			if (!Ledger.Finished && !dead) return false;
			if (!running) return true;
			running = false;
			outcome = Ledger.Won ? "Victory" : dead ? "Defeat - crew lost" : "Defeat - bankruptcy";
			GameManager.Instance.EndRound(GameManager.RoundID);
			return true;
		}

		public bool IsRegister(GameObject target) => running && target.TryGetComponent<RestaurantOffice>(out _);

		private bool Staff(PlayerScript player) => running && player != null && crew.Contains(player.Mind) &&
			player.Mind.Body == player && !player.playerHealth.IsDead && !player.playerHealth.IsCrit;

		public void Deposit(HandApply hand)
		{
			if (!Staff(hand.PerformerPlayerScript) || hand.HandSlot.ItemObject != hand.HandObject) return;
			var prefab = Spawn.DeterminePrefab(hand.HandObject);
			if (prefab == null || !cash.TryGetValue(prefab, out int denomination)) return;
			int count = hand.HandObject.TryGetComponent<Stackable>(out var stack) ? stack.Amount : 1;
			if (count < 1 || !StationInventory.ServerDespawn(hand.HandSlot)) return;
			Ledger.Deposit((long)count * denomination);
			Chat.AddExamineMsgFromServer(hand.Performer, $"Deposit received. Balance {Ledger.Cash:N0} credits.");
			CheckEnd();
		}

		public string Command(PlayerScript player, string command)
		{
			if (!Staff(player)) return "Restaurant staff only.";
			var args = command.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
			int index = args.Length > 1 && int.TryParse(args[1], out int id) && id > 0 ? id - 1 : -1;
			const int pageSize = 8;
			var output = new StringBuilder();
			int Page(int count) => Math.Clamp(index, 0, (count - 1) / pageSize);
			void Navigation(string section, int page, int count)
			{
				output.AppendLine();
				if (page > 0) output.Append($"Back   diner {section} {page}     ");
				if ((page + 1) * pageSize < count) output.Append($"Next   diner {section} {page + 2}     ");
				output.AppendLine("Home   diner help");
			}
			switch (args.FirstOrDefault())
			{
				case "open":
					if (Layout.Seating.Plan.Markers.Count == 0) return "Place a chair next to a table before opening. Seating updates every five seconds.";
					if (!listed.Any(x => x)) return "List at least one dish before opening.";
					if (!Ledger.Open) Announce("Open for business!", true);
					Ledger.SetOpen(true);
					output.AppendLine("Accepting arrivals. Take tickets at the cashier.");
					break;
				case "close":
					if (Ledger.Open) Announce("Closed to new guests. Finish existing orders.", true);
					Ledger.SetOpen(false);
					output.AppendLine("Arrivals paused. Check diner orders for remaining guests.");
					break;
				case "price":
				case "list":
				case "hide":
					if (index < 0 || index >= prices.Length || !ValidDish(Mode.Dishes[index])) return "Invalid dish. Type diner menu for numbers.";
					if (args[0] == "price")
					{
						if (args.Length != 3 || !int.TryParse(args[2], out int value) || value < 1) return "Enter a positive whole price.";
						prices[index] = value;
					}
					else
					{
						if (Ledger.Open && args[0] == "hide" && listed[index] && listed.Count(x => x) == 1)
							return "Close first or list another dish.";
						listed[index] = args[0] == "list";
					}
					index /= pageSize;
					goto case "menu";
				case "menu":
					int menu = Page(prices.Length);
					output.AppendLine($"<b>MENU   {menu + 1}/{(prices.Length + pageSize - 1) / pageSize}</b>")
						.AppendLine("ID<pos=9%>Dish<pos=52%>Listed<pos=68%>Price<pos=84%>Demand");
					for (int i = menu * pageSize; i < Math.Min((menu + 1) * pageSize, prices.Length); i++)
					{
						var dish = Mode.Dishes[i];
						int percent = Mode.Rules.Acceptance(dish.ReferencePrice, Ledger.Reputation, prices[i]);
						output.AppendLine($"{i + 1:00}<pos=9%>{dish.Label}<pos=52%>{(listed[i] ? "Yes" : "-")}<pos=68%>{prices[i]}<pos=84%>{percent}%");
					}
					output.AppendLine("\ndiner price 2 950     diner list 2     diner hide 2")
						.AppendLine("Demand estimates how many guests will pay your price.");
					Navigation("menu", menu, prices.Length);
					break;
				case "stock":
					int stock = Page(Mode.Supplies.Length);
					output.AppendLine($"<b>SUPPLIES   {stock + 1}/{(Mode.Supplies.Length + pageSize - 1) / pageSize}</b>")
						.AppendLine("ID<pos=9%>Item<pos=68%>Qty<pos=84%>Cost");
					for (int i = stock * pageSize; i < Math.Min((stock + 1) * pageSize, Mode.Supplies.Length); i++)
					{
						var s = Mode.Supplies[i];
						output.AppendLine($"{i + 1:00}<pos=9%>{s.Prefab}<pos=68%>{s.Count}<pos=84%>{s.Cost}");
					}
					output.AppendLine("\ndiner buy 3    Order item 3 for receiving.");
					Navigation("stock", stock, Mode.Supplies.Length);
					break;
				case "orders":
					output.AppendLine($"<b>SERVICE</b> In line {Line.Count} Served {Ledger.Served} Missed {Ledger.Missed}")
						.AppendLine("Table<pos=12%>Guest<pos=39%>Dish<pos=74%>Status<pos=90%>Left");
					foreach (var v in Visitors.Where(v => v.Order != null && !v.Order.Resolved).OrderBy(v => v.Order.Deadline))
					{
						int left = Math.Max(0, (int)Math.Ceiling(v.Order.Deadline - Now));
						string state = v.Seated ? "Seated" : v.Accepted ? "Walking" : "Ticket";
						output.AppendLine($"{v.TableNumber:00}<pos=12%>{v.Name}<pos=39%>{Mode.Dishes[v.Order.Dish].Label}<pos=74%>{state}<pos=90%>{left / 60}:{left % 60:00}");
					}
					output.AppendLine("\nRead the ticket for directions or examine a table.")
						.AppendLine("Refresh   diner orders     Home   diner help");
					break;
				case "buy":
					if (index < 0 || index >= Mode.Supplies.Length) return "Type diner stock to see supply numbers.";
					var supply = Mode.Supplies[index];
					if (supply.Cost == Ledger.Cash && (args.Length != 3 || args[2] != "bankrupt"))
						return $"This ends the round in bankruptcy. Confirm with diner buy {index + 1} bankrupt.";
					if (!traffic.HasFreighter || Spawn.GetPrefabByName(supply.Prefab) == null) return "Delivery unavailable.";
					if (!Ledger.Purchase(supply.Cost)) return "Insufficient funds.";
					Deliveries.Enqueue(supply);
					output.AppendLine($"Ordered {supply.Prefab}. Collect from the receiving bay.");
					if (CheckEnd()) return outcome;
					break;
				default:
					output.AppendLine("<b>SERVICE</b>")
						.AppendLine("diner open / diner close<pos=52%>Start or pause arrivals")
						.AppendLine("diner orders<pos=52%>Tickets and time left")
						.AppendLine("\n<b>OFFICE</b>")
						.AppendLine("diner menu<pos=52%>Dishes and prices")
						.AppendLine("diner stock<pos=52%>Supplies and tools")
						.AppendLine("diner help<pos=52%>Return here")
						.AppendLine("\nTake a ticket at the cashier.")
						.AppendLine("Put the dish on the guest's table or feed them for an extra tip.")
						.AppendLine("Collect cash from the guest's table. Use it on this terminal to deposit.");
					break;
			}
			return $"<b>ORBITAL DINER    {(Ledger.Open ? "OPEN" : "CLOSED")}</b>    {Ledger.Cash:N0} cr Rep {Ledger.Reputation}/100 Rush {Ledger.Tier + 1}\n\n" + output;
		}

		internal bool IsCounter() => HasTable(Layout.CashierCell);

		internal RestaurantOrder Quote(float spend)
		{
			var choices = Enumerable.Range(0, prices.Length).Where(i => listed[i] &&
				prices[i] <= Mode.Rules.Limit(Mode.Dishes[i].ReferencePrice, Ledger.Reputation, spend)).ToArray();
			if (choices.Length == 0) { Ledger.WalkAway(); return null; }
			int index = choices[Random.Range(0, choices.Length)];
			return new RestaurantOrder(index, prices[index], Mode.Rules.WaitSeconds(Ledger.Tier), Now);
		}

		internal void ExamineStation(GameObject subject, GameObject viewer, Vector3 mousePosition)
		{
			if (!running || Examine(subject, viewer)) return;
			if (IsRegister(subject) || (!subject.TryGetComponent<Shuttles.MatrixSync>(out _) &&
				Vector3.Distance(subject.AssumedWorldPosServer(), World(Layout.SignCell)) < 0.6f))
			{
				Chat.AddExamineMsgFromServer(viewer, $"Space Restaurant - {(Ledger.Open ? "open" : "closed")}. Reputation {Ledger.Reputation}/100 ({Ledger.Standing}).");
				return;
			}
			if (!subject.TryGetComponent<Shuttles.MatrixSync>(out var sync) ||
				sync.NetworkedMatrix.matrix != Station.Matrix || Vector3.Distance(viewer.AssumedWorldPosServer(), mousePosition) > 8) return;
			var pos = mousePosition.ToLocalInt(Station.Matrix);
			var places = Layout.Seating.Plan.Markers.Where(p => p.Value.Table == pos || p.Value.Seat == pos)
				.Select(p => Visitors.Find(v => v.TableNumber == p.Key)?.Description ?? $"Table {p.Key} - vacant.").ToArray();
			if (places.Length > 0)
			{
				Chat.AddExamineMsgFromServer(viewer, string.Join("\n", places));
				return;
			}
			if (pos != Layout.CashierCell || !IsCounter()) return;
			var guest = Line.FirstOrDefault(v => v.Order != null);
			Chat.AddExamineMsgFromServer(viewer, guest?.Description ?? "Cashier - take the ticket to accept an order.");
		}

		public bool Examine(GameObject body, GameObject viewer)
		{
			var visitor = Visitors.Find(v => v.Body == body);
			if (visitor == null || Vector3.Distance(viewer.AssumedWorldPosServer(), body.AssumedWorldPosServer()) > 8) return false;
			Chat.AddExamineMsgFromServer(viewer, visitor.Description);
			return true;
		}

		private bool Matches(GameObject item, RestaurantOrder order) =>
			item != null && Spawn.DeterminePrefab(item) == Mode.Dishes[order.Dish].Food &&
			Validations.HasItemTrait(item, CommonTraits.Instance.Food) &&
			item.TryGetComponent<Edible>(out var food) && food.IsWhole;

		internal void ServeTable(RestaurantVisitor guest)
		{
			var order = guest.Order;
			double now = Now;
			if (!running || !guest.Seated || order == null || order.Resolved || now >= order.Deadline ||
				denominations.Count != Bills.Length) return;
			var item = Station.Matrix.Get<Pickupable>(guest.MealCell, true)
				.FirstOrDefault(p => p.ItemSlot == null && !mealsTakenThisTick.Contains(p) && p.gameObject.activeInHierarchy && Matches(p.gameObject, order));
			if (item == null) return;
			if (item.TryGetComponent<Stackable>(out var stack))
			{
				if (!stack.ServerConsume(1)) return;
			}
			else
			{
				mealsTakenThisTick.Add(item);
				_ = Despawn.ServerSingle(item.gameObject);
			}
			Pay(guest, now);
		}

		public bool Serve(HandApply hand)
		{
			var guest = Visitors.Find(v => v.Body == hand.TargetObject);
			if (guest == null) return false;
			var order = guest.Order;
			double now = Now;
			if (!Staff(hand.PerformerPlayerScript) || order == null || order.Resolved || now >= order.Deadline ||
				!guest.Seated || hand.HandObject != hand.HandSlot.ItemObject || !Matches(hand.HandObject, order))
			{
				Chat.AddExamineMsgFromServer(hand.Performer, guest.Description);
				return true;
			}
			if (denominations.Count != Bills.Length || !StationInventory.ServerConsume(hand.HandSlot, 1)) return true;
			order.RecordFeeding(now);
			Pay(guest, now);
			return true;
		}

		private void Pay(RestaurantVisitor guest, double now)
		{
			var order = guest.Order;
			int oldPeak = Ledger.Peak;
			if (!Ledger.Complete(order, now, true)) return;
			int total = order.Price + Ledger.Tip(order, now);
			var paymentPosition = World(guest.MealCell);
			foreach (int bill in Bills)
			{
				int count = total / bill;
				if (count > 0) Spawn.ServerPrefab(denominations[bill], paymentPosition, count: count);
				total %= bill;
			}
			if (Ledger.Peak / 20 > oldPeak / 20) Announce($"New reputation milestone! {Ledger.Standing}", true);
			guest.Leave(order.HandFed ? "Thank you! I left an extra tip." : "Thanks for the meal!");
		}

		internal string Report() => $"{outcome}. Bank {Ledger.Cash:N0}. Reputation {Ledger.Reputation} (peak {Ledger.Peak}). " +
			$"Served {Ledger.Served}, missed {Ledger.Missed}, priced out {Ledger.Walkouts}. Revenue {Ledger.Revenue:N0} " +
			$"including {Ledger.Bonuses:N0} in tips. Spent {Ledger.Spent:N0}. Open {TimeSpan.FromSeconds(Ledger.OpenSeconds):hh\\:mm\\:ss}. " +
			$"Favourite dish: {(Ledger.Favourite < 0 ? "none" : Mode.Dishes[Ledger.Favourite].Label)}.";

		internal void Shutdown()
		{
			startupError = null;
			running = false;
			traffic?.Shutdown();
			traffic = null;
			PlayerSpawn.OnNewMindSpawnEvent -= Register;
			RequestExamineMessage.ServerExamining -= ExamineStation;
			if (Current == this) Current = null;
			foreach (var visitor in Visitors) visitor.Remove();
			Visitors.Clear();
		}

		private void OnDestroy() => Shutdown();
	}
}
