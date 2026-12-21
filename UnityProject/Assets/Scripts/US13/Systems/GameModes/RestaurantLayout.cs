using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using US13.Managers.MatrixManager;
using static US13.Systems.GameModes.RestaurantMarker.Role;

namespace US13.Systems.GameModes
{
	// Read after the ethereal items have registered, before the first flight is dispatched.
	internal sealed class RestaurantLayout
	{
		internal readonly Vector3Int CashierCell, SignCell, ReceivingCell, DropCell, FlybyFrom, FlybyTo;
		internal readonly Vector3Int[] Line;
		internal readonly Dictionary<int, Dock> Docks = new();
		internal readonly RestaurantSeating Seating;
		internal readonly int Freight;
		internal readonly List<Shuttle> Ships = new();

		internal sealed class Dock
		{
			internal Vector3Int Gate, EntryCell, Start, Outward;
		}

		internal sealed class Shuttle
		{
			internal MatrixInfo Matrix;
			internal Vector3Int SpawnCell, Door;
			internal bool Freight;
		}

		private static RestaurantMarker[] Markers(MatrixInfo info) => info.Matrix.MetaDataLayer.EtherealThings
			.Where(item => item != null).Select(item => item.GetComponent<RestaurantMarker>())
			.Where(marker => marker != null).OrderBy(marker => marker.Number).ToArray();

		internal RestaurantLayout(MatrixInfo station)
		{
			var markers = Markers(station);
			RestaurantMarker One(RestaurantMarker.Role kind, int? number = null)
			{
				var matches = markers.Where(m => m.Kind == kind && (!number.HasValue || m.Number == number)).ToArray();
				if (matches.Length != 1) throw new InvalidOperationException($"Expected one {kind} {number} marker, found {matches.Length}.");
				return matches[0];
			}

			CashierCell = One(Cashier).Cell;
			SignCell = One(Sign).Cell;
			ReceivingCell = One(Receiving).Cell;
			DropCell = One(Drop).Cell;
			FlybyFrom = One(FlybyStart).Cell;
			FlybyTo = One(FlybyEnd).Cell;
			var queue = markers.Where(m => m.Kind == Queue).ToArray();
			if (queue.Length == 0 || queue.Select(m => m.Number).Distinct().Count() != queue.Length)
				throw new InvalidOperationException("Place uniquely numbered queue markers, starting at the cashier.");
			Line = queue.Select(m => m.Cell).ToArray();
			if (Line.Distinct().Count() != Line.Length || (Line[0] - CashierCell).sqrMagnitude != 1)
				throw new InvalidOperationException("Queue cells must be distinct and begin next to the cashier.");
			Seating = station.Matrix.GetComponentInChildren<RestaurantSeating>();
			if (Seating == null) throw new InvalidOperationException("Place a RestaurantSeating generator on the station.");
			Seating.RefreshIfDue();

			Freight = One(FreightDock).Number;
			foreach (var gate in markers.Where(m => m.Kind is PassengerDock or FreightDock))
			{
				var entry = One(Entry, gate.Number).Cell;
				var delta = gate.Cell - entry;
				if (gate.Number <= 0 || (delta.x == 0) == (delta.y == 0)) throw new InvalidOperationException($"Align dock {gate.Number} with its entry.");
				Docks.Add(gate.Number, new Dock
				{
					Gate = gate.Cell, EntryCell = entry, Start = One(Approach, gate.Number).Cell,
					Outward = new Vector3Int(Math.Sign(delta.x), Math.Sign(delta.y), 0)
				});
			}

			foreach (var info in MatrixManager.Instance.ActiveMatricesList)
			{
				if (info.Matrix == null || info.Matrix == station.Matrix) continue;
				var ship = Markers(info);
				var spawn = ship.SingleOrDefault(m => m.Kind is PassengerSpawn or CourierSpawn);
				if (spawn == null) continue;
				Ships.Add(new Shuttle
				{
					Matrix = info, SpawnCell = spawn.Cell, Door = ship.Single(m => m.Kind == Ramp).Cell,
					Freight = spawn.Kind == CourierSpawn
				});
			}
			if (Docks.Count < 2 || !Ships.Any(s => !s.Freight) || !Ships.Any(s => s.Freight))
				throw new InvalidOperationException("Restaurant needs passenger and freight docks, and both shuttle types.");
		}
	}
}
