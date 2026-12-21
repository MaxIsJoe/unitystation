using UnityEngine;
using US13.Systems.Crafting;

namespace US13.Systems.GameModes
{
	[CreateAssetMenu(menuName = "ScriptableObjects/Restaurant/Dish")]
	public sealed class RestaurantDish : ScriptableObject
	{
		public Recipe Recipe;
		[Min(1)] public int ReferencePrice;
		[Range(1, 3)] public int Difficulty;
		public bool Starter;
		public string Label => Recipe.Name;
		public GameObject Food => Recipe.Output;
	}
}
