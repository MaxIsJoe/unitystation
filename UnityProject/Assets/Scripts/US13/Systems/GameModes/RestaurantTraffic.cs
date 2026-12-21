using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using US13.Managers.MatrixManager;
using US13.Objects.Doors;
using US13.Shuttles;
using US13.Core.Transform;
using US13.Tilemaps.Behaviours.Objects;
using Util;
using Random = UnityEngine.Random;
using static US13.Systems.GameModes.RestaurantManager;

namespace US13.Systems.GameModes
{
	// Dock positions and approach lanes correspond to the matrices in SpaceRestaurant.json.
	public static class RestaurantNavigation
	{
		public static float Speed(float distance, float seconds, bool passing)
		{
			// Limit speed by acceleration from rest and by the distance needed to brake.
			float cruise = passing ? 9f : 6f;
			float braking = Mathf.Sqrt(2f * 2.5f * Mathf.Max(distance, 0));
			return Mathf.Min(cruise, Mathf.Min(1f + 3f * seconds, Mathf.Max(0.4f, braking)));
		}

		// An opening needs an actual passenger before regular flybys can begin.
		public static bool ShouldStop(bool awaitingFirstGuest, int availableSeats, float stopChance, float roll) =>
			availableSeats > 0 && (awaitingFirstGuest || roll <= stopChance);

		public static bool CanDepart(bool clear, bool gateSealed, bool rampSealed) => clear && gateSealed && rampSealed;

		public static bool Aligned(Vector3 ramp, Vector3 target) =>
			((Vector2)(ramp - target)).sqrMagnitude <= 0.0001f;
	}

	internal sealed class RestaurantTraffic
	{
		private readonly RestaurantManager restaurant;
		private readonly List<Flight> ships = new();
		private double nextArrival;
		private bool awaitingFirstGuest = true;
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
			if (restaurant.Deliveries.Count > 0 && ships.All(s => s.Dock != restaurant.Layout.Freight))
				ships.Find(s => s.Freight && s.Idle)?.Dispatch(restaurant.Layout.Freight, 1);

			var book = restaurant.Ledger;
			if (!book.Open)
			{
				awaitingFirstGuest = true;
				nextArrival = 0;
				return;
			}
			if (awaitingFirstGuest && restaurant.Visitors.Any(v => !v.Flight.Freight)) awaitingFirstGuest = false;
			if (awaitingFirstGuest)
			{
				// A failed approach must not consume the first customer or the full arrival interval.
				if (ships.Any(s => !s.Freight && s.Pending > 0 && !s.ApproachStalled)) return;
				nextArrival = 0;
			}
			if (Now < nextArrival) return;
			var available = ships.Where(s => !s.Freight && s.Idle).ToArray();
			if (available.Length == 0) return;
			var chosen = available[Random.Range(0, available.Length)];
			var rules = restaurant.Mode.Rules;
			int tier = Mathf.Min(book.Tier, rules.Intervals.Length - 1);
			int count = Mathf.CeilToInt(Random.Range(rules.Minimum[tier], rules.Maximum[tier] + 1) * Mathf.Sqrt(staff));
			count = Mathf.Min(count, rules.MaxVisitors - ships.Sum(s => s.Pending) - restaurant.Visitors.Count);
			int dock = restaurant.Layout.Docks.Keys.FirstOrDefault(x => x != restaurant.Layout.Freight && ships.All(s => s.Dock != x));
			if (awaitingFirstGuest && (dock == 0 || count <= 0)) return;
			if (!RestaurantNavigation.ShouldStop(awaitingFirstGuest, count, rules.StopChance, Random.value)) dock = 0;
			if (dock == 0 && ships.Any(s => s.Passing)) return;
			chosen.Dispatch(dock, dock == 0 ? 0 : count);
			nextArrival = Now + rules.Intervals[tier];
		}

		internal void Shutdown()
		{
			foreach (var ship in ships) ship.Shutdown();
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
			private readonly GameObject waypoint;
			private readonly float originalSpeed, originalFastSpeed;
			private double legStarted, lastProgress, nextWarning;
			private float nearest;
			private bool gateHeld, rampHeld;
			private bool warned;
			private double boardingDeadline;
			private Vector3 RampTarget => restaurant.World(Berth.Gate + Berth.Outward);
			private Vector3 RampPosition => Markers.Door.ToWorld(Ship);
			private bool Aligned => RestaurantNavigation.Aligned(RampPosition, RampTarget) && !move.IsMoving;
			private bool Clear => !restaurant.Station.Matrix.Get<RegisterPlayer>(Berth.Gate, true).Any() &&
				!Ship.Matrix.Get<RegisterPlayer>(Markers.Door, true).Any();
			internal bool CanCross => phase == Phase.Berthed && Aligned && Open(gate) && Open(ramp);
			internal readonly MatrixInfo Ship;
			internal int Dock { get; private set; }
			internal bool Idle => phase == Phase.Parked;
			internal bool Passing => phase == Phase.Passing;
			internal readonly RestaurantLayout.Shuttle Markers;
			internal RestaurantLayout.Dock Berth => restaurant.Layout.Docks[Dock];
			internal bool Freight => Markers.Freight;
			internal int Pending => remaining;
			internal bool ApproachStalled => phase == Phase.Approach && move.TravelToObject == waypoint &&
				Now - lastProgress > 20;

			internal Flight(RestaurantManager restaurant, MatrixInfo ship, string name)
			{
				this.restaurant = restaurant;
				this.name = name;
				Ship = ship;
				Markers = restaurant.Layout.Ships.Single(s => s.Matrix == ship);
				move = ship.MatrixMove.NetworkedMatrixMove;
				home = move.TargetTransform.position;
				originalSpeed = move.AITravelSpeed;
				originalFastSpeed = move.AITravelSpeedFast;
				waypoint = new GameObject($"{name} flight target");
				waypoint.transform.SetParent(restaurant.transform);
			}

			internal void Dispatch(int dock, int passengers)
			{
				Dock = dock;
				remaining = passengers;
				closeAttempts = 0;
				warned = false;
				gate = ramp = null;
				nextWarning = 0;
				phase = dock == 0 ? Phase.Passing : Phase.Approach;
				// Approach and flyby endpoints are station-local mapper waypoints.
				Position(restaurant.World(dock == 0 ? restaurant.Layout.FlybyFrom : Berth.Start));
				if (dock != 0)
				{
					Logs.Loggy.Info($"{name} approaching berth {dock} with {passengers} scheduled visitor(s).");
					Announce($"{name} requesting docking clearance.");
				}
			}

			private void Position(Vector3 destination) => move.SynchronisePosition(move.TargetTransform.position, destination);

			private bool Travel(Vector3 destination)
			{
				// A docking target keeps the ship facing the station while backing out.
				// The native autopilot owns velocity, collision avoidance and network updates.
				waypoint.transform.position = destination;
				float distance = Vector2.Distance(move.TargetTransform.position, destination);
				if (!move.HasMoveToTarget || move.TravelToObject != waypoint)
				{
					legStarted = lastProgress = Now;
					nearest = distance;
					move.CentreObjectOverride = move.TargetTransform.gameObject;
					move.TargetFaceDirectionOverride = OrientationEnum.Default;
					move.IgnorePotentialCollisions = false;
					move.SetAITravelToPosition(destination, waypoint);
					// SetAITravelToPosition clears ApproachMatrix. The route planner needs
					// the host to distinguish a flush berth from an obstacle.
					move.ApproachMatrix = phase == Phase.Approach ? restaurant.Station : null;
					move.DepartureMatrix = phase == Phase.Departing ? restaurant.Station : null;
					if (phase == Phase.Approach) move.TargetFaceDirectionOverride = move.ForwardsDirection.ToOrientationEnum();
					move.HasMoveToTarget = true;
				}
				if (distance < nearest - 0.1f)
				{
					nearest = distance;
					lastProgress = Now;
				}
				float speed = RestaurantNavigation.Speed(distance, (float)(Now - legStarted), phase == Phase.Passing);
				move.AITravelSpeed = move.AITravelSpeedFast = speed;
				if (!move.AtAutopilotDestination || move.IsMoving || move.travelToWorldPOSOverride.HasValue)
				{
					if (Now - lastProgress > 20 && Now >= nextWarning)
					{
						nextWarning = Now + 45;
						Logs.Loggy.Warning($"{name} stalled on {phase} at {move.TargetTransform.position}, destination {destination}, " +
							$"blocked={move.AutopilotBlocked}, moving={move.IsMoving}, mass={move.Mass}, berth={Dock}.");
						Announce($"{name} holding for a clear flight path.");
					}
					return false;
				}

				StopFlight();
				Position(destination);
				return true;
			}

			private void StopFlight()
			{
				if (move == null || move.TravelToObject != waypoint) return;
				move.HasMoveToTarget = false;
				move.StopAutopilotThrust();
				move.WorldCurrentVelocity = Vector3.zero;
				move.TravelToObject = null;
				move.ApproachMatrix = move.DepartureMatrix = null;
				move.TargetFaceDirectionOverride = OrientationEnum.Default;
				move.CentreObjectOverride = null;
				move.travelToWorldPOSOverride = null;
				move.AITravelSpeed = originalSpeed;
				move.AITravelSpeedFast = originalFastSpeed;
			}

			private static bool Open(DoorMasterController door) =>
				door != null && !door.IsClosed && !door.IsPerformingAction;

			private static bool Sealed(DoorMasterController door) =>
				door != null && door.IsClosed && !door.IsPerformingAction;

			private void LocateDoors()
			{
				if (gate == null)
				{
					gate = restaurant.Station.Matrix.Get<DoorMasterController>(Berth.Gate, true).FirstOrDefault();
					if (gate != null) gateHeld = gate.BlockAutoClose;
				}
				if (ramp == null)
				{
					ramp = Ship.Matrix.Get<DoorMasterController>(Markers.Door, true).FirstOrDefault();
					if (ramp != null) rampHeld = ramp.BlockAutoClose;
				}
			}

			private void OpenDoors()
			{
				if (!Aligned) return;
				LocateDoors();
				if (gate == null || ramp == null) return;
				gate.ToggleBlockAutoClose(true);
				ramp.ToggleBlockAutoClose(true);
				if (Sealed(gate)) gate.Open();
				if (Sealed(ramp)) ramp.Open();
			}

			private void ReleaseDoors()
			{
				if (gate != null) gate.ToggleBlockAutoClose(gateHeld);
				if (ramp != null) ramp.ToggleBlockAutoClose(rampHeld);
				gate = ramp = null;
			}

			internal void Shutdown()
			{
				StopFlight();
				ReleaseDoors();
				Object.Destroy(waypoint);
			}

			private void Depart()
			{
				remaining = 0;
				phase = Phase.Closing;
				deadline = Now;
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
						// Compensate for the actual ramp offset, including translated matrix pivots.
						var destination = move.TargetTransform.position + (RampTarget - RampPosition);
						if (!Travel(destination) || !Aligned) break;
						deadline = Now + 12;
						phase = Phase.Opening;
						OpenDoors();
						break;
					case Phase.Opening:
						if (Aligned && Open(gate) && Open(ramp))
						{
							phase = Phase.Berthed;
							boardingDeadline = Now + 45;
							nextGuest = Now + 1;
							Announce($"{name} docked at berth {Dock}.");
							break;
						}
						if (Now >= deadline)
						{
							Logs.Loggy.Warning($"{name} could not open berth {Dock}. Aligned={Aligned}, gate={gate}, ramp={ramp}.");
							if (Freight) Refund();
							Announce($"{name} could not open berth {Dock}. Check both airlocks.");
							Depart();
						}
						else OpenDoors();
						break;
					case Phase.Berthed:
						if (!Freight && !restaurant.Ledger.Open) remaining = 0;
						if (remaining > 0 && Now >= boardingDeadline)
						{
							Logs.Loggy.Warning($"{name} timed out with {remaining} pending at berth {Dock}. " +
								$"Open={CanCross}, clear={Clear}, spawn occupied={Ship.Matrix.Get<RegisterPlayer>(Markers.SpawnCell, true).Any()}.");
							if (Freight) Refund();
							remaining = 0;
							Announce($"{name} stopped boarding. Clear the ramp at berth {Dock}.");
						}
						if (remaining == 0 && !restaurant.Visitors.Any(v => v.Flight == this))
						{
							Depart();
							break;
						}
						if (!CanCross)
						{
							OpenDoors();
							if (Now >= nextWarning)
							{
								nextWarning = Now + 30;
								Announce($"{name} boarding paused. Check berth {Dock}.");
							}
							break;
						}
						if (remaining > 0 && Now >= nextGuest && Clear &&
							!Ship.Matrix.Get<RegisterPlayer>(Markers.SpawnCell, true).Any())
						{
							nextGuest = Now + 2;
							var visitor = RestaurantVisitor.SpawnAt(restaurant, this);
							if (visitor == null)
							{
								nextGuest = Now + 5;
								break;
							}
							restaurant.Visitors.Add(visitor);
							remaining--;
							boardingDeadline = Now + 45;
						}
						break;
					case Phase.Closing:
						LocateDoors();
						if (RestaurantNavigation.CanDepart(Clear, Sealed(gate), Sealed(ramp)))
						{
							ReleaseDoors();
							phase = Phase.Departing;
							Announce($"{name} departing berth {Dock}.");
							goto case Phase.Departing;
						}
						if (Now < deadline) break;
						deadline = Now + 3;
						if (Clear)
						{
							if (Open(gate)) gate.Close();
							if (Open(ramp)) ramp.Close();
						}
						if (++closeAttempts >= 3 && !warned)
						{
							warned = true;
							Announce($"{name} holding at berth {Dock}. Clear both airlocks and check their seals.");
						}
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
