using NeatWin.Core;

namespace NeatWin.Tests;

public sealed class SmartPersonalizationTests
{
    [Fact]
    public void AutoPersonalization_PairwiseCorrectionMovesBiasTowardCorrectedArchetype()
    {
        var chosen = new SmartLearningSnapshot(
            AutoLayoutArchetype.EqualColumns,
            Enumerable.Repeat(0.0, SmartPersonalizationState.AutoFeatureCount).ToArray(),
            new Dictionary<nint, RectI>());
        var correctedFeatures = Enumerable.Repeat(0.0, SmartPersonalizationState.AutoFeatureCount).ToArray();
        correctedFeatures[6] = 0.8;
        correctedFeatures[7] = 0.9;

        var learned = SmartPersonalizationLearner.LearnAutoCorrection(
            SmartPersonalizationState.Default,
            chosen,
            AutoLayoutArchetype.FocusLeft,
            correctedFeatures,
            confidence: 1.0);

        Assert.True(learned.AutoArchetypeBias[(int)AutoLayoutArchetype.FocusLeft] > 0);
        Assert.True(learned.AutoArchetypeBias[(int)AutoLayoutArchetype.EqualColumns] < 0);
        Assert.True(learned.AutoFeatureWeights[6] > 0);
        Assert.True(learned.AutoFeatureWeights[7] > 0);
        Assert.Equal(1, learned.AutoCorrectionSamples);
    }
}
