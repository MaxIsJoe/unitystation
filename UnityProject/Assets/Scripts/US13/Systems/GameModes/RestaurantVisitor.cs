using System;
using System.Linq;
using UnityEngine;
using US13.Core.Chat;
using US13.Core.Lifecycle;
using US13.Core.Physics;
using US13.Objects.Engineering;
using US13.HealthV2.Living;
using US13.Items;
using US13.Items.Others;
using US13.Mobs.BrainAI;
using US13.Objects.Furniture;
using US13.Objects;
using US13.Player;
using StationInventory = US13.Systems.Inventory.Inventory;
using US13.Systems.Inventory;
using US13.Systems.Lobby;
using US13.UI.Systems.Character;
using Util;
using Random = UnityEngine.Random;
using static US13.Systems.GameModes.RestaurantManager;

namespace US13.Systems.GameModes
{
	internal sealed class RestaurantVisitor
	{
		private enum Stage { Disembark, Queue, Wait, Dine, Deliver, Return, Board }
		private readonly RestaurantManager restaurant;
		private readonly PlayerScript actor;
		private readonly BrainMobAI brain;
		private readonly float spend;
		private readonly Vector3Int seat;
		private bool PlayerControlled => actor.Mind != null && actor.Mind.IsActivelyControlling(Body);
		private static readonly string[]                 Uniforms = { "BlueShirtAndTie", "BlueSuit", "MedicalScrubsBlue", "BlueGalaxySuit" };
		private Stage stage;
		private Vector3Int? target;
		private double timeout, nextMove, nextPulse;
		private Pickupable ticket;
		private Paper printedSlip;
		private string ticketText;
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
		private Vector3Int Local => actor.RegisterPlayer.LocalPositionServer;
		private bool Ashore => actor.RegisterPlayer.Matrix == restaurant.Station.Matrix;
		internal bool Seated => Accepted && Ashore && chair != null && actor.playerMove.IsBuckled &&
			actor.playerMove.BuckledToObject.gameObject == chair.gameObject && Local == placeMarker.Seat &&
			!actor.playerHealth.IsDead && !actor.playerHealth.IsCrit;
		internal string Description => Order == null ? $"{Name} - {(Flight.Freight ? "courier" : "passenger")}" :
			$"{Name} - Table {TableNumber} - {restaurant.Mode.Dishes[Order.Dish].Label} ({Order.Price} cr). " +
			$"{(Accepted ? "Accepted" : "Take the ticket")}. {Math.Max(0, Math.Ceiling(Order.Deadline - Now))}s left.";

		internal static RestaurantVisitor SpawnAt(RestaurantManager restaurant, RestaurantTraffic.Flight flight)
		{
			var prefab = Spawn.GetPrefabByName("BlueprintHumanNPC");
			if (prefab == null) return null;
			var marker = Spawn.ServerPrefab(prefab, flight.Markers.SpawnCell.ToWorld(flight.Ship.Matrix), AutoOnSpawnServerHook: false);
			if (!marker.Successful) return null;
			GameObject body;
			string guestName = restaurant.NextName();
			try
			{
				var blueprint = marker.GameObject.GetComponent<PlayerBlueprint>();
				var sheet = CharacterSheet.GenerateRandomCharacter(restaurant.Mode.PassengerSpecies);
				if (sheet.Species == "Human") sheet.Species = "HumanNPC";
				sheet.Name = guestName;
				blueprint.CharacterSheet = sheet;
				blueprint.nonImportantMind = true;
				Spawn._ServerFireClientServerSpawnHooks(marker);
				body = blueprint.spawnedObject;
			}
			finally { _ = Despawn.ServerSingle(marker.GameObject); }
			if (body == null) return null;
			var actor = body.GetComponent<PlayerScript>();
			if (actor == null || actor.Traversal == null)
			{
				_ = Despawn.ServerSingle(body);
				return null;
			}
			if (actor.playerName != guestName) actor.PlayerScriptVisible.SyncPlayerName(actor.playerName, guestName);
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
			brain = actor.playerHealth.brain?.GetBodyPartBehavior<BrainMobAI>();
			if (brain != null) brain.Graph = manager.Mode.VisitGraph;
			var slot = actor.DynamicItemStorage.GetNamedItemSlots(NamedSlot.uniform).FirstOrDefault(s => s.IsEmpty);
			if (slot != null)
			{
				var outfit = Spawn.GetPrefabByName(flight.Freight ? "BlueShirtAndTie" : Uniforms[Random.Range(0, Uniforms.Length)]);
				if (outfit != null) StationInventory.ServerSpawnPrefab(outfit, slot);
			}
			seat = flight.Berth.Gate;
			actor.playerHealth.OnDeath += OnDeath;
			Change(Stage.Disembark, 30);
		}

		private void Change(Stage next, int seconds)
		{
			actor.Traversal.CancelCurrentTraversalImmediately();
			target = null;
			stage = next;
			timeout = Now + seconds;
		}

		private void Say(string text) => Chat.AddLocalMsgToChat($"{Name} says, \"{text}\"", Body);

		// Brain graphs sleep on matrices without players. The round clock also drives the
		// same movement step on an empty shuttle so visitors can cross the airlock.
		internal void Navigate()
		{
			if (departed || target == null || Now < nextMove || actor.Traversal.IsTraversing || actor.playerMove.IsMoving ||
				actor.playerHealth.IsCrit || actor.playerHealth.IsDead || PlayerControlled) return;
			nextMove = Now + 0.35;
			if (Local == target.Value) return;
			if ((Local - target.Value).sqrMagnitude == 1) actor.Traversal.Move(target.Value);
			else actor.Traversal.QueueMovementGoal(target.Value, strategies: brain?.Settings.TraversalStrategies, cancelOnSlip: true);
		}

		private bool Walk(Vector3Int destination)
		{
			if (target != destination)
			{
				actor.Traversal.CancelCurrentTraversalImmediately();
				target = destination;
			}
			if (brain == null || !brain.CanRun || brain.Graph == null) Navigate();
			return Local == destination && !actor.playerMove.IsMoving;
		}

		private void FindCounter()
		{
			int place = restaurant.Line.IndexOf(this);
			if (place < 0 || place >= Layout.Line.Length || !Walk(Layout.Line[place]) || place != 0 || !restaurant.IsCounter()) return;
			TableNumber = restaurant.FindFreeSeat();
			if (TableNumber == 0) return;
			placeMarker = Layout.Seating.Plan.Markers[TableNumber];
			Order = restaurant.Quote(spend);
			if (Order == null) { Leave("Too expensive for me!"); return; }
			Change(Stage.Wait, Order.Duration);
			PrintTicket();
			if (Order == null) return;
			Say($"One {restaurant.Mode.Dishes[Order.Dish].Label}, please! Take my ticket for table {TableNumber}.");
		}

		private void PrintTicket()
		{
			var paper = Spawn.ServerPrefab("Paper", restaurant.World(Layout.CashierCell)).GameObject;
			if (paper == null || !paper.TryGetComponent(out ticket) || !paper.TryGetComponent<Paper>(out var slip))
			{
				Leave("The printer is jammed.");
				return;
			}
			printedSlip = slip;
			ticketText = $"TABLE {TableNumber}  /  {Name}\n" +
				$"{restaurant.Mode.Dishes[Order.Dish].Label}  -  {Order.Price} cr\n" +
				placeMarker.Directions;
			slip.SetServerString(ticketText);
			ticket.OnInventoryMoveServerEvent.AddListener(OnTicketMoved);
		}

		private void OnTicketMoved(GameObject item)
		{
			if (departed || actor.playerHealth.IsDead || stage != Stage.Wait || Order == null || Now >= Order.Deadline || ticket == null || item != ticket.gameObject) return;
			var slot = ticket.ItemSlot;
			var player = slot?.RootPlayer()?.GetComponent<PlayerScript>();
			if (!restaurant.IsCashier(player) || !player.DynamicItemStorage.GetHandSlots().Contains(slot) ||
				!Order.Accept(Now)) return;
			ticket.OnInventoryMoveServerEvent.RemoveListener(OnTicketMoved);
			ticket = null;
			restaurant.Line.Remove(this);
			Change(Stage.Dine, Order.Duration);
			Chat.AddExamineMsgFromServer(player.gameObject, Description);
			Say($"I'll be at table {TableNumber}.");
		}

		private void Dine()
		{
			if (!restaurant.HasTable(MealCell)) { Leave("My table is gone!"); return; }
			if (!Seated)
			{
				var destination = placeMarker.Seat;
				if (actor.playerMove.IsBuckled)
				{
					if (chair != null && actor.playerMove.BuckledToObject == chair.GetComponent<UniversalObjectPhysics>() &&
						Local != destination) chair.TryUnbuckle(actor);
					return;
				}
				if (!Walk(destination)) return;
				chair = restaurant.EmptyChair(destination);
				if (chair == null) return;
				chair.BucklePlayer(actor);
			}
			if (Seated) restaurant.ServeTable(this);
		}

		internal bool Tick()
		{
			if (departed) return true;
			if (Body != null && actor.playerHealth.IsDead)
			{
				OnDeath();
				return true;
			}
			if (Body == null || PlayerControlled)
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
				if (stage == Stage.Return || stage == Stage.Board || !Ashore) { Remove(); return true; }
				Leave("I can't get through.");
			}
			switch (stage)
			{
				case Stage.Disembark:
					if (!Ashore)
					{
						var ramp = Flight.Markers.Door;
						Walk(Local == ramp ? ramp - Flight.Berth.Outward : ramp);
						break;
					}
					if (Walk(Flight.Berth.EntryCell))
					{
						if (!Flight.Freight) restaurant.Line.Add(this);
						Change(Flight.Freight ? Stage.Deliver : Stage.Queue, Flight.Freight ? 100 : 600);
					}
					break;
				case Stage.Queue:
					FindCounter();
					break;
				case Stage.Wait:
					if (!restaurant.IsCounter() || !Ashore) { Leave("Where did the counter go?"); break; }
					Walk(Layout.Line[0]);
					if (ticket != null && ticket.ItemSlot != null) OnTicketMoved(ticket.gameObject);
					else if (ticket == null || !ticket.gameObject.activeInHierarchy) PrintTicket();
					break;
				case Stage.Dine:
					Dine();
					if (Order == null) break;
					if (reminders == 0 && Now >= Order.Deadline - Order.Duration / 2d)
					{
						reminders++;
						Say($"Any news about my {restaurant.Mode.Dishes[Order.Dish].Label}?");
					}
					else if (reminders == 1 && Now >= Order.Deadline - 30)
					{
						reminders++;
						Say("My shuttle leaves in thirty seconds!");
					}
					break;
				case Stage.Deliver:
					if (!Walk(Layout.ReceivingCell)) break;
					Deliver();
					Leave("Delivery for the kitchen!");
					break;
				case Stage.Return:
					if (!Ashore) { Change(Stage.Board, 20); break; }
					Walk(Local == seat ? seat + Flight.Berth.Outward : seat);
					break;
				case Stage.Board:
					if (actor.RegisterPlayer.Matrix != Flight.Ship.Matrix || !Walk(Flight.Markers.SpawnCell)) break;
					Remove();
					return true;
			}
			return false;
		}

		private void Deliver()
		{
			if (!deliveryPending) return;
			deliveryPending = false;
			var cargo = restaurant.Deliveries.Peek();
			var drop = restaurant.World(Layout.DropCell);
			var crate     = Spawn.ServerPrefab("WoodenCrate", drop).GameObject;
			var container = crate == null ? null : crate.GetComponent<ObjectContainer>();
			var goods = Spawn.ServerPrefab(cargo.Prefab, drop, count: cargo.Count);
			if (!goods.Successful)
			{
				if (crate != null) _ = Despawn.ServerSingle(crate);
				Flight.Refund();
				return;
			}
			restaurant.Deliveries.Dequeue();
			foreach (var item in goods.GameObjects)
			{
				if (item == null || !item.activeInHierarchy) continue;
				if (item.TryGetComponent<APCPoweredDevice>(out var device)) device.ChangeToSelfPowered();
				if (item.TryGetComponent<UniversalObjectPhysics>(out var physics) && physics.IsNotPushable)
					physics.ServerSetAnchored(false, Body);
				if (container != null && item.TryGetComponent<Pickupable>(out _)) container.StoreObject(item);
			}
			Announce($"{cargo.Prefab} delivered to receiving.", true);
		}

		internal void Leave(string reason)
		{
			Say(reason);
			Release();
			Change(Stage.Return, 75);
		}

		private void Release()
		{
			restaurant.Line.Remove(this);
			if (ticket != null)
			{
				ticket.OnInventoryMoveServerEvent.RemoveListener(OnTicketMoved);
				if (ticket.ItemSlot == null && ticket.gameObject.activeInHierarchy) _ = Despawn.ServerSingle(ticket.gameObject);
				ticket = null;
			}
			if (Body != null && Order != null)
			{
				RestaurantPatienceMessage.UpdateGuest(actor, null);
				if (chair != null && actor.playerMove.BuckledToObject == chair.GetComponent<UniversalObjectPhysics>())
					chair.TryUnbuckle(actor);
			}
			TableNumber = 0;
			placeMarker = null;
			Order = null;
		}

		private void OnDeath()
		{
			// Cancel synchronously without despawning the body during health callbacks.
			died = true;
			if (Order != null && printedSlip != null && printedSlip.ServerString == ticketText)
				printedSlip.SetServerString("CANCELLED\n" + ticketText);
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
			if (Body.TryGetComponent<RestaurantFoodReceiver>(out var receiver)) UnityEngine.Object.Destroy(receiver);
			if (died || PlayerControlled || actor.playerHealth.IsDead) return;
			actor.Traversal.CancelCurrentTraversalImmediately();
			_ = Despawn.ServerSingle(Body);
		}
	}
}
