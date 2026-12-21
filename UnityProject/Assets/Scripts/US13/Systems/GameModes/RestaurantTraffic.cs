using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using US13.Managers.MatrixManager;
using US13.Objects.Doors;
using US13.Shuttles;
using Random = UnityEngine.Random;
using static US13.Systems.GameModes.RestaurantManager;

namespace US13.Systems.GameModes
{
	// Dock positions and approach lanes correspond to the matrices in SpaceRestaurant.json.
	internal sealed class RestaurantTraffic
	{
		private readonly RestaurantManager restaurant;
		private readonly List<Flight> ships = new();
		private double nextArrival;
		internal bool HasFreighter => ships.Any(x => x.Freight);

		internal RestaurantTraffic(RestaurantManager restaurant)
		{
			this.restaurant = restaurant;
			foreach (var ship in restaurant.Layout.Ships)
				ships.Add(new Flight(restaurant, ship.Matrix, ship.Matrix.Matrix.transform.parent.name));
		}

		internal void Tick(int staff)
		{
			foreach (var ship in ships) ship.Tick();
			if (restaurant.Deliveries.Count > 0)
				ships.Find(s => s.Freight && s.Idle)?.Dispatch(restaurant.Layout.Freight, 1);

			var book = restaurant.Ledger;
			if (!book.Open || Now < nextArrival) return;
			var available = ships.Where(s => !s.Freight && s.Idle).ToArray();
			if (available.Length == 0) return;
			var chosen = available[Random.Range(0, available.Length)];
			var rules = restaurant.Mode.Rules;
			int tier = Mathf.Min(book.Tier, rules.Intervals.Length - 1);
			int count = Mathf.CeilToInt(Random.Range(rules.Minimum[tier], rules.Maximum[tier] + 1) * Mathf.Sqrt(staff));
			count = Mathf.Min(count, rules.MaxVisitors - ships.Sum(s => s.Pending) - restaurant.Visitors.Count);
			int dock = restaurant.Layout.Docks.Keys.FirstOrDefault(x => x != restaurant.Layout.Freight && ships.All(s => s.Dock != x));
			if (count <= 0 || Random.value > rules.StopChance) dock = 0;
			if (dock == 0 && ships.Any(s => s.Passing)) return;
			chosen.Dispatch(dock, dock == 0 ? 0 : count);
			nextArrival = Now + rules.Intervals[tier];
		}

		internal sealed class Flight
		{
			private enum Phase { Parked, Passing, Approach, Opening, Berthed, Closing, Departing }
			private Phase phase;
			private readonly RestaurantManager restaurant;
			private readonly NetworkedMatrixMove move;
			private readonly Vector3 home;
			private readonly string name;
			private DoorMasterController ramp, gate;
			private double deadline, nextGuest;
			private int remaining;
			private int closeAttempts;
			internal readonly MatrixInfo Ship;
			internal int Dock { get; private set; }
			internal bool Idle => phase == Phase.Parked;
			internal bool Passing => phase == Phase.Passing;
			internal readonly RestaurantLayout.Shuttle Markers;
			internal RestaurantLayout.Dock Berth => restaurant.Layout.Docks[Dock];
			internal bool Freight => Markers.Freight;
			internal int Pending => remaining;

			internal Flight(RestaurantManager restaurant, MatrixInfo ship, string name)
			{
				this.restaurant = restaurant;
				this.name = name;
				Ship = ship;
				Markers = restaurant.Layout.Ships.Single(s => s.Matrix == ship);
				move = ship.MatrixMove.NetworkedMatrixMove;
				home = move.TargetTransform.position;
			}

			internal void Dispatch(int dock, int passengers)
			{
				Dock = dock;
				remaining = passengers;
				closeAttempts = 0;
				phase = dock == 0 ? Phase.Passing : Phase.Approach;
				// Approach and flyby endpoints are station-local mapper waypoints.
				Position(restaurant.World(dock == 0 ? restaurant.Layout.FlybyFrom : Berth.Start));
				if (dock != 0) Announce($"{name} requesting docking clearance.");
			}

			private void Position(Vector3 destination) => move.SynchronisePosition(move.TargetTransform.position, destination);

			private bool Travel(Vector3 destination)
			{
				var next = Vector3.MoveTowards(move.TargetTransform.position, destination, 1.5f);
				Position(next);
				return next == destination;
			}

			private void Depart()
			{
				remaining = 0;
				phase = Phase.Closing;
				deadline = Now + 3;
				foreach (var door in new[] { gate, ramp })
				{
					if (door == null) continue;
					door.ToggleBlockAutoClose(false);
					if (!door.IsClosed) door.Close();
				}
			}

			private void Park()
			{
				Position(home);
				Dock = 0;
				phase = Phase.Parked;
			}

			internal void Tick()
			{
				switch (phase)
				{
					case Phase.Passing:
						if (Travel(restaurant.World(restaurant.Layout.FlybyTo))) Park();
						break;
					case Phase.Approach:
						if (!Travel(restaurant.World(Berth.Gate + Berth.Outward - Markers.Door))) break;
						gate = restaurant.Station.Matrix.Get<DoorMasterController>(Berth.Gate, true).FirstOrDefault();
						ramp = Ship.Matrix.Get<DoorMasterController>(Markers.Door, true).FirstOrDefault();
						if (gate == null || ramp == null) { if (Freight) Refund(); Depart(); break; }
						foreach (var door in new[] { gate, ramp })
						{
							door.ToggleBlockAutoClose(true);
							if (door.IsClosed) door.Open();
						}
						deadline = Now + 8;
						phase = Phase.Opening;
						break;
					case Phase.Opening:
						if (gate == null || ramp == null || Now >= deadline) { if (Freight) Refund(); Depart(); break; }
						if (gate.IsClosed || ramp.IsClosed) break;
						phase = Phase.Berthed;
						nextGuest = Now + 1;
						break;
					case Phase.Berthed:
						if (!Freight && !restaurant.Ledger.Open) remaining = 0;
						if (remaining > 0 && Now >= nextGuest)
						{
							remaining--;
							nextGuest = Now + 2;
							var visitor = RestaurantVisitor.SpawnAt(restaurant, this);
							if (visitor != null) restaurant.Visitors.Add(visitor);
							else if (Freight) Refund();
						}
						if (remaining == 0 && !restaurant.Visitors.Any(v => v.Flight == this)) Depart();
						break;
					case Phase.Closing:
						if (Now < deadline) break;
						if ((gate != null && !gate.IsClosed) || (ramp != null && !ramp.IsClosed))
						{
							if (++closeAttempts < 5) { Depart(); break; }
							// Both thresholds have independent atmosphere barriers.
							Announce($"{name} departing with a blocked airlock. Check dock {Dock}.");
						}
						phase = Phase.Departing;
						break;
					case Phase.Departing:
						if (Travel(restaurant.World(Berth.Start))) Park();
						break;
				}
			}

			internal void Refund()
			{
				if (restaurant.Deliveries.Count == 0) return;
				var order = restaurant.Deliveries.Dequeue();
				restaurant.Ledger.Refund(order.Cost);
				Announce($"Delivery failed. Refunded {order.Cost} credits for {order.Prefab}.");
			}
		}
	}
}
