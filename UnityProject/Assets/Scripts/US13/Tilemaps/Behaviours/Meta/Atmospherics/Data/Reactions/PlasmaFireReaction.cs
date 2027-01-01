using UnityEngine;
using US13.Tilemaps.Behaviours.Meta.Utils;

namespace US13.Tilemaps.Behaviours.Meta.Atmospherics.Data.Reactions
{
	public class PlasmaFireReaction : SpreadingFireReaction
	{

		public override bool HasFuel(GasMix gasMix)
		{
			return gasMix.GetMoles(Gas.Plasma) >= 0.5f;
		}

		protected override bool Burn(GasMix gasMix, MetaDataNode node, float temperature)
		{
			var energyReleased = 0f;
			float oldHeatCapacity = gasMix.WholeHeatCapacity;

			//More plasma released at higher temperatures
			float temperatureScale;

			if (temperature > AtmosDefines.PLASMA_UPPER_TEMPERATURE)
			{
				temperatureScale = 1;
			}
			else
			{
				//Will be decimal until PLASMA_UPPER_TEMPERATURE is reached
				temperatureScale = (temperature - AtmosDefines.PLASMA_MINIMUM_BURN_TEMPERATURE) /
				                   (AtmosDefines.PLASMA_UPPER_TEMPERATURE - AtmosDefines.PLASMA_MINIMUM_BURN_TEMPERATURE);
			}

			if (temperatureScale > 0)
			{
				//Handle plasma burning
				var oxygenMoles = gasMix.GetMoles(Gas.Oxygen);
				var plasmaMoles = gasMix.GetMoles(Gas.Plasma);

				float plasmaBurnRate;
				var oxygenBurnRate = AtmosDefines.OXYGEN_BURN_RATE_BASE - temperatureScale;

				var superSaturation = oxygenMoles / plasmaMoles > AtmosDefines.SUPER_SATURATION_THRESHOLD;

				if (oxygenMoles > plasmaMoles * AtmosDefines.PLASMA_OXYGEN_FULLBURN)
				{
					plasmaBurnRate = (plasmaMoles * temperatureScale) / AtmosDefines.PLASMA_BURN_RATE_DELTA;
				}
				else
				{
					plasmaBurnRate = (temperatureScale * (oxygenMoles / AtmosDefines.PLASMA_OXYGEN_FULLBURN)) / AtmosDefines.PLASMA_BURN_RATE_DELTA;
				}

				if (plasmaBurnRate > AtmosConstants.MINIMUM_HEAT_CAPACITY)
				{
					//Ensures matter is conserved properly
					plasmaBurnRate = Mathf.Min(plasmaBurnRate, plasmaMoles, oxygenMoles / oxygenBurnRate);

					gasMix.SetGas(Gas.Plasma, plasmaMoles - plasmaBurnRate);
					gasMix.SetGas(Gas.Oxygen, oxygenMoles - (plasmaBurnRate * oxygenBurnRate));

					if (superSaturation)
					{
						gasMix.AddGasWithTemperature(Gas.Tritium, plasmaBurnRate, gasMix.Temperature);
					}
					else
					{
						gasMix.AddGasWithTemperature(Gas.CarbonDioxide, plasmaBurnRate * 0.75f, gasMix.Temperature);
						gasMix.AddGasWithTemperature(Gas.WaterVapor, plasmaBurnRate * 0.25f, gasMix.Temperature);
					}

					energyReleased += AtmosDefines.FIRE_PLASMA_ENERGY_RELEASED * plasmaBurnRate;
				}
			}

			if (energyReleased > 0)
			{
				var newHeatCapacity = gasMix.WholeHeatCapacity;
				if (newHeatCapacity > AtmosConstants.MINIMUM_HEAT_CAPACITY)
				{
					gasMix.SetTemperature((gasMix.Temperature * oldHeatCapacity + energyReleased) / newHeatCapacity);
					return true;
				}
			}

			return false;
		}
	}
}
