namespace PcSwitch.Core.Engine;

/// <summary>
/// Choisit le nombre de flux parallèles (2 à 4) d'après le débit réellement mesuré : on en ajoute un,
/// on regarde si ça va plus vite, et on revient en arrière sinon (cas d'un vieux disque dur).
/// </summary>
internal sealed class LaneTuner(int min, int max)
{
    /// <summary>Gain minimal pour garder un flux de plus.</summary>
    private const double WorthIt = 1.07;

    /// <summary>Nombre de mesures à attendre avant de retenter après un essai sans gain.</summary>
    private const int CooldownSamples = 10;

    private double _before;
    private bool _trying;
    private int _cooldown = 1;

    public int Current { get; private set; } = min;

    /// <param name="rate">Débit moyen depuis la mesure précédente.</param>
    public int Sample(double rate)
    {
        if (rate <= 0) return Current;
        if (_trying)
        {
            _trying = false;
            if (rate < _before * WorthIt)
            {
                Current--;
                _cooldown = CooldownSamples;
                return Current;
            }
            _cooldown = 1;
        }
        if (_cooldown > 0) _cooldown--;
        if (_cooldown == 0 && Current < max)
        {
            _before = rate;
            _trying = true;
            Current++;
        }
        return Current;
    }
}
