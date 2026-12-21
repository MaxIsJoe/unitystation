using System;
using UnityEngine;
using US13.Core.Chat;
using US13.Core.Lifecycle;
using US13.Mobs.BrainAI;
using US13.Mobs.BrainAI.Actions;
using US13.Objects.Furniture;
using US13.Player;
using US13.Systems.Inventory;
using Util;
using Random = UnityEngine.Random;
using static US13.Systems.GameModes.RestaurantManager;

namespace US13.Systems.GameModes
{
	internal sealed class RestaurantVisitor : IShuttlePassenger, IQueuedCustomer, ITicketCustomer, ISeatedCustomer, ICargoCourier
	{
		private enum Stage { Disembark, Queue, Wait, Dine, Deliver, Return, Board }
		private readonly RestaurantManager restaurant;
		private readonly PlayerScript actor;
		private readonly HumanoidNpc npc;
		private readonly float spend;
		private bool PlayerControlled => npc.PlayerControlled;
		private static readonly string[] Uniforms = { "BlueShirtAndTie", "BlueSuit", "MedicalScrubsBlue", "BlueGalaxySuit" };
		private Stage stage;
		private double timeout, nextPulse;
		private NpcTicket ticket;
		private bool finishedTrip;
		private bool died;
		private BuckleInteract chair;
		internal int TableNumber { get; private set; }
		internal string Name => actor.playerName;
		internal bool Accepted => Order?.Accepted == true;
		private RestaurantLayout Layout => restaurant.Layout;
		private SeatingPlan.Marker placeMarker;
		internal Vector3Int MealCell => placeMarker.Table;
		private bool departed;
		private int reminders;
		private bool deliveryPending;
		internal readonly RestaurantTraffic.Flight Flight;
		internal GameObject Body => actor == null ? null : actor.gameObject;
		internal RestaurantOrder Order { get; private set; }
		private Vector3Int Local => npc.Local;
		private bool Ashore => actor.RegisterPlayer.Matrix == restaurant.Station.Matrix;
		internal bool Seated => Accepted && Ashore && chair != null && actor.playerMove.IsBuckled &&
			actor.playerMove.BuckledToObject.gameObject == chair.gameObject && Local == placeMarker.Seat &&
			!actor.playerHealth.IsDead && !actor.playerHealth.IsCrit;
		internal string Description => Order == null ? $"{Name} - {(Flight.Freight ? "courier" : "passenger")}" :
			$"{Name} - Table {TableNumber} - {restaurant.Mode.Dishes[Order.Dish].Label} ({Order.Price} cr). " +
			$"{(Accepted ? "Accepted" : "Take the ticket")}. {Math.Max(0, Math.Ceiling(Order.Deadline - Now))}s left.";

		internal static RestaurantVisitor SpawnAt(RestaurantManager restaurant, RestaurantTraffic.Flight flight)
		{
			var prefab = restaurant.Mode.PassengerBlueprint;
			if (prefab == null) prefab = Spawn.GetPrefabByName("BlueprintHumanNPC");
			var profiles = restaurant.Mode.PassengerProfiles;
			var profile = profiles is { Length: > 0 } ? profiles[Random.Range(0, profiles.Length)] : null;
			string guestName = restaurant.NextName();
			var sheet = HumanoidNpcSpawner.CreateCharacter(prefab, guestName, profile);
			if (sheet == null) return null;
			var npc = HumanoidNpcSpawner.SpawnAt(prefab,
				flight.Markers.SpawnCell.ToWorld(flight.Ship.Matrix), sheet, restaurant.Mode.VisitGraph, true);
			if (npc == null) return null;
			var actor = npc.Actor;
			if (actor.Traversal == null)
			{
				Logs.Loggy.Error($"Cannot disembark {guestName} ({sheet.Species}) at berth {flight.Dock}. The spawned body has no traversal component.");
				_ = Despawn.ServerSingle(npc.gameObject);
				return null;
			}
			if (actor.playerName != guestName) actor.PlayerScriptVisible.SyncPlayerName(actor.playerName, guestName);
			Logs.Loggy.Info($"Spawned {guestName} ({sheet.Species}) aboard {flight.Ship.Name} at berth {flight.Dock}.");
			return new RestaurantVisitor(restaurant, flight, actor);
		}

		private RestaurantVisitor(RestaurantManager manager, RestaurantTraffic.Flight flight, PlayerScript player)
		{
			restaurant = manager;
			Flight = flight;
			actor = player;
			if (!Body.TryGetComponent<RestaurantFoodReceiver>(out _)) Body.AddComponent<RestaurantFoodReceiver>();
			deliveryPending = flight.Freight;
			spend = Random.Range(manager.Mode.Rules.MinSpend, manager.Mode.Rules.MaxSpend);
			npc = player.GetComponent<HumanoidNpc>();
			npc.Activity = this;
			npc.Equip(NamedSlot.uniform, flight.Freight ? "BlueShirtAndTie" : Uniforms[Random.Range(0, Uniforms.Length)]);
			actor.playerHealth.OnDeath += OnDeath;
			Change(Stage.Disembark, 30);
		}

		private void Change(Stage next, int seconds)
		{
			npc.StopWalking();
			stage = next;
			timeout = Now + seconds;
		}

		bool IShuttlePassenger.Arriving => stage == Stage.Disembark;
		bool IShuttlePassenger.Returning => stage == Stage.Return;
		bool IShuttlePassenger.Boarding => stage == Stage.Board;
		bool IShuttlePassenger.CanCross => Flight.CanCross;
		bool IShuttlePassenger.Ashore => Ashore;
		bool IShuttlePassenger.OnBoard => actor.RegisterPlayer.Matrix == Flight.Ship.Matrix;
		Vector3Int IShuttlePassenger.Ramp => Flight.Markers.Door;
		Vector3Int IShuttlePassenger.Outward => Flight.Berth.Outward;
		Vector3Int IShuttlePassenger.Entry => Flight.Berth.EntryCell;
		Vector3Int IShuttlePassenger.Gate => Flight.Berth.Gate;
		Vector3Int IShuttlePassenger.ShuttleSeat => Flight.Markers.SpawnCell;
		void IShuttlePassenger.Arrived() => Change(Flight.Freight ? Stage.Deliver : Stage.Queue, Flight.Freight ? 100 : 600);
		void IShuttlePassenger.Boarded() => Change(Stage.Board, 20);
		void IShuttlePassenger.FinishTrip() => finishedTrip = true;

		bool IQueuedCustomer.Queuing => stage == Stage.Queue;
		int IQueuedCustomer.QueueIndex => restaurant.Line.IndexOf(this);
		Vector3Int[] IServiceCounter.Line => Layout.Line;
		bool IServiceCounter.CounterOpen => Ashore && restaurant.IsCounter();
		bool ITicketCustomer.WaitingForTicket => stage == Stage.Wait;
		void ITicketCustomer.CounterClosed() => Leave("Where did the counter go?");

		void IQueuedCustomer.JoinQueue()
		{
			if (!restaurant.Line.Contains(this)) restaurant.Line.Add(this);
		}

		bool IQueuedCustomer.RequestService()
		{
			if (!Ashore || !restaurant.IsCounter()) { Leave("Where did the counter go?"); return true; }
			if (!npc.Walk(Layout.Line[0])) return false;
			TableNumber = restaurant.FindFreeSeat();
			if (TableNumber == 0) return false;
			placeMarker = Layout.Seating.Plan.Markers[TableNumber];
			Order = restaurant.Quote(spend);
			if (Order == null) Leave("Too expensive for me!");
			else Change(Stage.Wait, Order.Duration);
			return true;
		}

		void ITicketCustomer.PresentTicket()
		{
			if (ticket != null) return;
			PrintTicket();
			if (Order != null) npc.Say($"One {restaurant.Mode.Dishes[Order.Dish].Label}, please! Take my ticket for table {TableNumber}.");
		}

		void ITicketCustomer.CheckTicket()
		{
			if (ticket == null || ticket.Missing) PrintTicket();
			else ticket.CheckHand();
		}

		private void PrintTicket()
		{
			ticket?.Dispose();
			var text = $"TABLE {TableNumber}  /  {Name}\n" +
				$"{restaurant.Mode.Dishes[Order.Dish].Label}  -  {Order.Price} cr\n" +
				placeMarker.Directions;
			ticket = NpcTicket.Print(restaurant.World(Layout.CashierCell), text, AcceptTicket);
			if (ticket == null) Leave("The printer is jammed.");
		}

		private bool AcceptTicket(PlayerScript player)
		{
			if (departed || actor.playerHealth.IsDead || stage != Stage.Wait || Order == null ||
				Now >= Order.Deadline || !restaurant.IsCashier(player) || !Order.Accept(Now)) return false;
			restaurant.Line.Remove(this);
			Change(Stage.Dine, Order.Duration);
			Chat.AddExamineMsgFromServer(player.gameObject, Description);
			npc.Say($"I'll be at table {TableNumber}.");
			return true;
		}

		bool ISeatedCustomer.Dining => stage == Stage.Dine;
		bool ISeatedCustomer.TakeSeat()
		{
			if (!restaurant.HasTable(MealCell)) { Leave("My table is gone!"); return true; }
			return Seated || npc.Sit(placeMarker.Seat, restaurant.EmptyChair, ref chair);
		}

		void ISeatedCustomer.CheckMeal()
		{
			if (Seated) restaurant.ServeTable(this);
		}

		bool ICargoCourier.Delivering => stage == Stage.Deliver;
		Vector3Int ICargoCourier.ReceivingCell => Layout.ReceivingCell;
		void ICargoCourier.DropOff()
		{
			Deliver();
			Leave("Delivery for the kitchen!");
		}

		// Business deadlines and cleanup must continue even if the graph is paused.
		internal bool Tick()
		{
			if (departed) return true;
			if (Body != null && actor.playerHealth.IsDead)
			{
				OnDeath();
				return true;
			}
			if (finishedTrip || Body == null || PlayerControlled)
			{
				Remove();
				return true;
			}
			if (Order != null)
			{
				if (!Layout.Seating.Plan.Markers.TryGetValue(TableNumber, out var current) || current.Table != MealCell)
				{
					Order.Cancel();
					Leave("My seat is gone!");
				}
				else if (Now >= Order.Deadline)
				{
					restaurant.Ledger.Complete(Order, Now, false);
					Leave("I can't wait any longer!");
				}
				else if (Now >= nextPulse)
				{
					nextPulse = Now + 2;
					RestaurantPatienceMessage.UpdateGuest(actor, Order);
				}
			}
			if (Order == null && Now >= timeout)
			{
				if (stage == Stage.Disembark)
					Logs.Loggy.Warning($"{Name} failed to disembark at berth {Flight.Dock}. Cell {Local}, " +
						$"ashore={Ashore}, open={Flight.CanCross}, traversing={actor.Traversal.IsTraversing}, graph={restaurant.Mode.VisitGraph}.");
				if (stage == Stage.Return || stage == Stage.Board || !Ashore) { Remove(); return true; }
				Leave("I can't get through.");
			}
			if (stage == Stage.Dine && Order != null)
			{
				if (reminders == 0 && Now >= Order.Deadline - Order.Duration / 2d)
				{
					reminders++;
					npc.Say($"Any news about my {restaurant.Mode.Dishes[Order.Dish].Label}?");
				}
				else if (reminders == 1 && Now >= Order.Deadline - 30)
				{
					reminders++;
					npc.Say("My shuttle leaves in thirty seconds!");
				}
			}
			return false;
		}

		private void Deliver()
		{
			if (!deliveryPending) return;
			deliveryPending = false;
			var cargo = restaurant.Deliveries.Peek();
			if (!HumanoidItems.Deliver(Body, restaurant.World(Layout.DropCell), cargo.Prefab, cargo.Count, "WoodenCrate"))
			{
				Flight.Refund();
				return;
			}
			restaurant.Deliveries.Dequeue();
			Announce($"{cargo.Prefab} delivered to receiving.", true);
		}

		internal void Leave(string reason)
		{
			npc.Say(reason);
			Release();
			Change(Stage.Return, 75);
		}

		private void Release()
		{
			restaurant.Line.Remove(this);
			ticket?.Dispose();
			ticket = null;
			if (Body != null && Order != null)
			{
				RestaurantPatienceMessage.UpdateGuest(actor, null);
				npc.Stand(chair);
			}
			TableNumber = 0;
			placeMarker = null;
			Order = null;
		}

		private void OnDeath()
		{
			// Cancel synchronously without despawning the body during health callbacks.
			died = true;
			ticket?.Cancel();
			Order?.Cancel();
			Remove();
		}

		internal void Remove()
		{
			if (departed) return;
			departed = true;
			if (actor != null && actor.playerHealth != null) actor.playerHealth.OnDeath -= OnDeath;
			Release();
			if (deliveryPending) { deliveryPending = false; Flight.Refund(); }
			if (Body == null) return;
			npc.Activity = null;
			if (Body.TryGetComponent<RestaurantFoodReceiver>(out var receiver)) UnityEngine.Object.Destroy(receiver);
			if (died || PlayerControlled || actor.playerHealth.IsDead) return;
			npc.StopWalking();
			_ = Despawn.ServerSingle(Body);
		}
	}
}
