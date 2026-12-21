using System;
using System.Linq;
using UnityEngine;
using US13.Core.Lifecycle;
using US13.Core.Physics;
using US13.Items.Others;
using US13.Objects;
using US13.Objects.Engineering;
using US13.Player;
using US13.Systems.Inventory;
using Util;

namespace US13.Mobs.BrainAI
{
	/// <summary>Tracks a paper handoff until an eligible player takes it in a hand.</summary>
	public sealed class NpcTicket : IDisposable
	{
		private readonly Paper paper;
		private readonly string text;
		private readonly Func<PlayerScript, bool> accept;
		private Pickupable item;
		public bool Missing => item == null || (item.ItemSlot == null && !item.gameObject.activeInHierarchy);

		private NpcTicket(Paper paper, Pickupable item, string text, Func<PlayerScript, bool> accept)
		{
			this.paper = paper;
			this.item = item;
			this.text = text;
			this.accept = accept;
			paper.SetServerString(text);
			item.OnInventoryMoveServerEvent.AddListener(OnMoved);
		}

		public static NpcTicket Print(Vector3 position, string text, Func<PlayerScript, bool> accept)
		{
			var obj = Spawn.ServerPrefab("Paper", position).GameObject;
			if (obj == null) return null;
			if (obj.TryGetComponent<Pickupable>(out var item) && obj.TryGetComponent<Paper>(out var paper))
				return new NpcTicket(paper, item, text, accept);
			_ = Despawn.ServerSingle(obj);
			return null;
		}

		private void OnMoved(GameObject obj)
		{
			if (item != null && obj == item.gameObject) CheckHand();
		}

		public void CheckHand()
		{
			if (item == null) return;
			var slot = item.ItemSlot;
			var player = slot?.RootPlayer()?.GetComponent<PlayerScript>();
			if (player == null || !player.DynamicItemStorage.GetHandSlots().Contains(slot) || !accept(player)) return;
			item.OnInventoryMoveServerEvent.RemoveListener(OnMoved);
			item = null;
		}

		public void Cancel()
		{
			if (paper != null && paper.ServerString == text) paper.SetServerString("CANCELLED\n" + text);
		}

		public void Dispose()
		{
			if (item == null) return;
			item.OnInventoryMoveServerEvent.RemoveListener(OnMoved);
			if (item.ItemSlot == null && item.gameObject.activeInHierarchy) _ = Despawn.ServerSingle(item.gameObject);
			item = null;
		}
	}

	public static class HumanoidItems
	{
		public static bool Deliver(GameObject courier, Vector3 drop, string prefab, int count, string cratePrefab)
		{
			var goods = Spawn.ServerPrefab(prefab, drop, count: count);
			if (!goods.Successful) return false;
			var crate = string.IsNullOrEmpty(cratePrefab) ? null : Spawn.ServerPrefab(cratePrefab, drop).GameObject;
			var container = crate == null ? null : crate.GetComponent<ObjectContainer>();
			foreach (var item in goods.GameObjects)
			{
				if (item == null || !item.activeInHierarchy) continue;
				if (item.TryGetComponent<APCPoweredDevice>(out var device)) device.ChangeToSelfPowered();
				if (item.TryGetComponent<UniversalObjectPhysics>(out var physics) && physics.IsNotPushable)
					physics.ServerSetAnchored(false, courier);
				if (container != null && item.TryGetComponent<Pickupable>(out _)) container.StoreObject(item);
			}
			return true;
		}
	}
}
