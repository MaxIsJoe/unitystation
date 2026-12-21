using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using US13.Managers.NetworkManagement;
using US13.Objects.Directionals;
using US13.Objects.Furniture;
using US13.Tilemaps.Behaviours.Meta;
using US13.Tilemaps.Behaviours.Objects;
using US13.Tilemaps.Utils;
using Util;

namespace US13.Systems.GameModes
{
	// Only the generator is mapped. The server owns the generated markers, so saving a
	// running matrix never bakes an old seating plan into the next round.
	public sealed class RestaurantSeating : ItemMatrixSystemInit
	{
		public override int Priority => 99;
		internal readonly SeatingPlan Plan = new();
		private double nextScan;

		public override void Initialize()
		{
			if (CustomNetworkManager.IsServer) Scan();
		}

		internal void RefreshIfDue()
		{
			if (Time.timeAsDouble >= nextScan && metaTileMap != null) Scan();
		}

		private void Scan()
		{
			nextScan = Time.timeAsDouble + 5;
			var chairs = new Dictionary<Vector3Int, Vector3Int>();
			foreach (var buckle in metaTileMap.GetComponentsInChildren<BuckleInteract>())
			{
				if (!buckle.isActiveAndEnabled || buckle.forceLayingDown || buckle.DoResistUncuffed ||
					!buckle.TryGetComponent<RegisterTile>(out var tile) || tile.Matrix != metaTileMap.matrix) continue;
				var facing = buckle.TryGetComponent<Rotatable>(out var rotation)
					? rotation.CurrentDirection.ToLocalVector3Int() : Vector3Int.zero;
				chairs[tile.LocalPositionServer] = facing;
			}
			Plan.Generate(chairs, cell => metaTileMap.GetTile(cell, LayerType.Tables) != null);
		}
	}

	public sealed class SeatingPlan
	{
		public sealed class Marker
		{
			public readonly Vector3Int Seat, Table;
			public readonly string Directions;

			internal Marker(Vector3Int seat, Vector3Int table, string directions)
			{
				Seat = seat;
				Table = table;
				Directions = directions;
			}
		}

		private static readonly Vector3Int[] Adjacent =
			{ Vector3Int.down, Vector3Int.right, Vector3Int.up, Vector3Int.left };
		private readonly Dictionary<Vector3Int, int> numbers = new();
		private readonly SortedDictionary<int, Marker> markers = new();
		public IReadOnlyDictionary<int, Marker> Markers => markers;

		public void Generate(IReadOnlyDictionary<Vector3Int, Vector3Int> chairs, Func<Vector3Int, bool> isTable)
		{
			// Keep numbers stable across expansion. A removed chair must never redirect a live ticket.
			markers.Clear();
			int row = 0, column = 0;
			int? previousY = null;
			foreach (var pair in chairs.OrderByDescending(p => p.Key.y).ThenBy(p => p.Key.x))
			{
				var seat = pair.Key;
				var direction = pair.Value;
				if (direction.sqrMagnitude != 1 || !isTable(seat + direction))
					direction = Adjacent.FirstOrDefault(d => isTable(seat + d));
				if (direction == Vector3Int.zero) continue;
				if (previousY != seat.y)
				{
					previousY = seat.y;
					row++;
					column = 0;
				}
				column++;
				if (!numbers.TryGetValue(seat, out int number)) numbers.Add(seat, number = numbers.Count + 1);
				string side = direction == Vector3Int.left ? "west" : direction == Vector3Int.right ? "east" :
					direction == Vector3Int.up ? "north" : "south";
				markers.Add(number, new Marker(seat, seat + direction,
					$"Row {row} from the north, chair {column} from the left. Serve {side} of the chair."));
			}
		}
	}
}
