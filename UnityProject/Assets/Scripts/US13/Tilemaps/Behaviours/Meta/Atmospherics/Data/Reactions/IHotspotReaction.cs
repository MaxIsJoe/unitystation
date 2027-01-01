namespace US13.Tilemaps.Behaviours.Meta.Atmospherics.Data.Reactions
{
	/// <summary>
	/// A registered reaction whose fuel can sustain a hotspot, even if it cannot spread.
	/// </summary>
	public interface IHotspotReaction : Reaction
	{
		/// <summary>
		/// Check the fuel threshold for a visible fire. Reaction rates have separate mole thresholds.
		/// </summary>
		bool HasFuel(GasMix gasMix);
	}
}
