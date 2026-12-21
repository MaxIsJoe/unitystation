using Mirror;
using UnityEngine;
using UnityEngine.UI;
using US13.Messages.Server;
using US13.Player;

namespace US13.Systems.GameModes
{
	public sealed class RestaurantPatienceMessage : ServerMessage<RestaurantPatienceMessage.NetMessage>
	{
		public struct NetMessage : NetworkMessage
		{
			public uint Guest;
			public float Remaining;
			public int Duration;
		}

		// Periodic snapshots also reach late joins and players entering the dining room.
		public static void UpdateGuest(PlayerScript guest, RestaurantOrder order)
		{
			var message = new NetMessage
			{
				Guest = guest.netId,
				Duration = order?.Duration ?? 0,
				Remaining = order == null ? 0 : (float)(order.Deadline - RestaurantManager.Now)
			};
			if (order == null) SendToAll(message);
			else SendToNearbyPlayers(guest.transform.position, message);
		}

		public override void Process(NetMessage msg)
		{
			if (!NetworkClient.spawned.TryGetValue(msg.Guest, out var guest)) return;
			var ring = guest.GetComponentInChildren<RestaurantPatienceRing>();
			if (msg.Duration <= 0 || msg.Remaining <= 0)
			{
				if (ring != null) Object.Destroy(ring.gameObject);
				return;
			}
			if (ring == null)
			{
				var root = new GameObject("Guest patience", typeof(RectTransform), typeof(Canvas));
				root.transform.SetParent(guest.transform, false);
				root.transform.localPosition = new Vector3(0.36f, 0.58f, 0);
				root.transform.localScale = Vector3.one * 0.01f;
				var canvas = root.GetComponent<Canvas>();
				canvas.renderMode = RenderMode.WorldSpace;
				canvas.sortingLayerName = "UI";
				canvas.sortingOrder = 5;
				ring = root.AddComponent<RestaurantPatienceRing>();
				ring.rectTransform.sizeDelta = new Vector2(28, 28);
				ring.raycastTarget = false;
			}
			ring.SetTime(msg.Remaining, msg.Duration);
		}
	}

	public sealed class RestaurantPatienceRing : Graphic
	{
		private float deadline, refreshBy, duration;
		private int segments;
		private const int Steps = 60;

		internal void SetTime(float remaining, int total)
		{
			deadline = Time.time + remaining;
			refreshBy = Time.time + 6;
			duration = total;
			Update();
		}

		private void Update()
		{
			if (Time.time >= refreshBy || Time.time >= deadline)
			{
				Destroy(gameObject);
				return;
			}
			int left = Mathf.CeilToInt(Steps * Mathf.Clamp01((deadline - Time.time) / duration));
			if (left == segments) return;
			segments = left;
			SetVerticesDirty();
		}

		protected override void OnPopulateMesh(VertexHelper mesh)
		{
			mesh.Clear();
			Color32 remaining = segments > Steps / 2 ? new Color32(75, 231, 159, 255) :
				segments > Steps / 5 ? new Color32(255, 193, 64, 255) : new Color32(255, 76, 70, 255);
			for (int i = 0; i < Steps; i++)
			{
				float a = i * Mathf.PI * 2 / Steps;
				float b = (i + 1) * Mathf.PI * 2 / Steps;
				var start = new Vector3(Mathf.Sin(a), Mathf.Cos(a));
				var end = new Vector3(Mathf.Sin(b), Mathf.Cos(b));
				int index = mesh.currentVertCount;
				var tint = i < segments ? remaining : new Color32(28, 33, 44, 210);
				mesh.AddVert(start * 8, tint, Vector2.zero);
				mesh.AddVert(start * 14, tint, Vector2.zero);
				mesh.AddVert(end * 14, tint, Vector2.zero);
				mesh.AddVert(end * 8, tint, Vector2.zero);
				mesh.AddTriangle(index, index + 1, index + 2);
				mesh.AddTriangle(index, index + 2, index + 3);
			}
		}
	}
}
