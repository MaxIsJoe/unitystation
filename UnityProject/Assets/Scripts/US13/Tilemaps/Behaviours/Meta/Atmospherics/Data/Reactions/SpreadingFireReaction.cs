using UnityEngine;

namespace US13.Tilemaps.Behaviours.Meta.Atmospherics.Data.Reactions
{
	/// <summary>
	/// Register a subclass in GasReactions to let a spark start a local burn.
	/// Only a successful burn can ignite connected tiles on the next fire tick.
	/// </summary>
	public abstract class SpreadingFireReaction : IHotspotReaction
	{
		public virtual bool Satisfies(GasMix gasMix) => HasFuel(gasMix);

		public abstract bool HasFuel(GasMix gasMix);

		// Override for interactions between different fuels. Shared atmosphere and
		// hotspot checks still apply to both tiles.
		public virtual bool CanSpreadTo(MetaDataNode source, MetaDataNode target)
		{
			return HasFuel(target.GasMixLocal);
		}

		internal static float ReactionTemperature(GasMix gasMix, MetaDataNode node)
		{
			return Mathf.Max(gasMix.Temperature, node.Hotspot?.IgnitionTemperature ?? 0f);
		}

		public void React(GasMix gasMix, MetaDataNode node)
		{
			var hotspot = node.Hotspot;
			var temperature = ReactionTemperature(gasMix, node);
			if (hotspot != null && hotspot.IgnitionTemperature > 0)
			{
				// Mixing can quench the spark between exposure and this tick.
				hotspot.IgnitionTemperature = 0;
				if (temperature > gasMix.Temperature && !node.ReactionManager.IsAllowedHotSpot(node, temperature))
					return;
			}

			// Keep the strongest flame and its spread rule together until the next fire tick.
			if (Burn(gasMix, node, temperature) && hotspot != null && temperature > hotspot.FlameTemperature)
			{
				hotspot.FlameTemperature = temperature;
				hotspot.FlameSource = this;
			}

			if (gasMix.Temperature > AtmosDefines.FIRE_MINIMUM_TEMPERATURE_TO_EXIST)
			{
				node.ReactionManager.ExposeHotspot(node.LocalPosition, doExposure: false);
			}
		}

		/// <summary>Apply the gas-specific chemistry and return true only if it released heat.</summary>
		protected abstract bool Burn(GasMix gasMix, MetaDataNode node, float temperature);
	}
}
