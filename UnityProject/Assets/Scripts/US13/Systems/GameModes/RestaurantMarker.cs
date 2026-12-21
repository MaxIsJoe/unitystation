using UnityEngine;
using US13.Items.Others;

namespace US13.Systems.GameModes
{
	// MatrixSystemItem variants are visible to mappers and hidden during play.
	[RequireComponent(typeof(EtherealThing))]
	public sealed class RestaurantMarker : MonoBehaviour
	{
		// Table and Seat keep their serialized IDs for older maps. RestaurantSeating generates both at runtime.
		public enum Role
		{
			Cashier, Queue, Table, Seat, Sign, PassengerDock, FreightDock, Entry,
			Approach, Receiving, Drop, FlybyStart, FlybyEnd, PassengerSpawn, CourierSpawn, Ramp
		}

		public Role Kind;
		[Tooltip("Queue order starts at 1. Match each dock with its entry and approach number.")]
		[Min(1)] public int Number = 1;
		[HideInInspector]
		public string Directions;
		public Vector3Int Cell => new(Mathf.RoundToInt(transform.localPosition.x), Mathf.RoundToInt(transform.localPosition.y), 0);

#if UNITY_EDITOR
		private void OnDrawGizmosSelected()
		{
			UnityEditor.Handles.Label(transform.position, $"{Kind} {Number} {Directions}");
		}
#endif
	}
}
