#if USE_FP16
#if MIXED_PRECISION
#define AdaptiveFloat float
#define AdaptiveFloat3 float3
#define AdaptiveTexture Texture2D<float4>
#else
#define AdaptiveFloat min16float
#define AdaptiveFloat3 min16float3
#define AdaptiveTexture Texture2D<min16float4>
#endif
#define AdaptiveFloat2 min16float2
#define AdaptiveFloat4 min16float4
#else
    #define AdaptiveFloat float
    #define AdaptiveFloat2 float2
    #define AdaptiveFloat3 float3
    #define AdaptiveFloat4 float4
    #define AdaptiveTexture Texture2D<float4>
#endif

AdaptiveTexture CurrentFrame : register(t0);
AdaptiveTexture PreviousFrame : register(t1);
Texture2D<float4> MotionVectors : register(t2);
SamplerState LinearClamp : register(s0);

cbuffer UpscaleParameters : register(b0)
{
    float2 TexelSize;
    float RawPhaseOrGain;
    float HistoryScale;
    float2 OutputSize;
    float2 SourceSize;
    float2 CropOffset;
    float RawSharpness;
    float ReconstructionStrength;
    float StretchToFill;
};

static const AdaptiveFloat Sharpness = (AdaptiveFloat)RawSharpness;
static const AdaptiveFloat PhaseOrGain = (AdaptiveFloat)RawPhaseOrGain;

struct VertexOutput
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

VertexOutput VSMain(uint vertexId : SV_VertexID)
{
    VertexOutput output;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    output.Position = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    output.Uv = uv;
    return output;
}

AdaptiveFloat Luma(AdaptiveFloat3 colour)
{
    return dot(colour, AdaptiveFloat3(0.2126, 0.7152, 0.0722));
}

AdaptiveFloat3 ToHistorySpace(AdaptiveFloat3 colour)
{
    return AdaptiveFloat3(
        colour.r * 0.25 +
        colour.g * 0.5 +
        colour.b * 0.25,
        colour.r * 0.5 -
        colour.b * 0.5,
        colour.g * 0.5 -
        colour.r * 0.25 -
        colour.b * 0.25);
}

AdaptiveFloat3 FromHistorySpace(AdaptiveFloat3 colour)
{
    return AdaptiveFloat3(
        colour.x + colour.y - colour.z,
        colour.x + colour.z,
        colour.x - colour.y - colour.z);
}

bool TryMapContentUv(float2 outputUv, out float2 contentUv)
{
#if SAME_ASPECT
    contentUv = outputUv;
    return true;
#else
    float2 crossProduct = SourceSize * OutputSize.yx;
    bool stretch = StretchToFill > 0.5;
    contentUv = outputUv;

    if (!stretch)
    {
        if (crossProduct.y > crossProduct.x)
        {
            float inverseWidth = crossProduct.y / crossProduct.x;
            contentUv.x =
                outputUv.x * inverseWidth - (inverseWidth - 1.0) * 0.5;
        }
        else
        {
            float inverseHeight = crossProduct.x / crossProduct.y;
            contentUv.y =
                outputUv.y * inverseHeight - (inverseHeight - 1.0) * 0.5;
        }
    }

    return stretch ||
        (all(contentUv >= 0.0) && all(contentUv <= 1.0));
#endif
}

AdaptiveFloat3 SampleCurrentDirect(float2 uv)
{
    return CurrentFrame.SampleLevel(LinearClamp, uv, 0).rgb;
}

AdaptiveFloat3 SamplePreviousDirect(float2 uv)
{
    return PreviousFrame.SampleLevel(LinearClamp, uv, 0).rgb;
}

float4 PSPassthrough(VertexOutput input) : SV_Target
{
    float2 uv;
    if (!TryMapContentUv(input.Uv, uv))
        return float4(0.0, 0.0, 0.0, 1.0);

    return float4(SampleCurrentDirect(uv), 1.0);
}



float4 PSDownsampleLuma(VertexOutput input) : SV_Target
{
    float2 texel = TexelSize;
    float2 uv = input.Uv;
    AdaptiveFloat sum =
        Luma(
            CurrentFrame.SampleLevel(
                LinearClamp,
                uv + float2(-2.0, -2.0) * texel,
                0).rgb) +
        Luma(
            CurrentFrame.SampleLevel(
                LinearClamp,
                uv + float2(2.0, -2.0) * texel,
                0).rgb) +
        Luma(
            CurrentFrame.SampleLevel(
                LinearClamp,
                uv + float2(-2.0, 2.0) * texel,
                0).rgb) +
        Luma(
            CurrentFrame.SampleLevel(
                LinearClamp,
                uv + float2(2.0, 2.0) * texel,
                0).rgb);
    return (sum * 0.25).xxxx;
}

static const float MotionSearchEarlyOut = 0.0035;

AdaptiveFloat MotionCost(float2 uv, float2 candidateTexels)
{
    float2 sourceTexel = TexelSize;
    float2 previousUv = uv - candidateTexels * sourceTexel;

    float2 pyramidTexel = 1.0 / OutputSize;
    const float2 taps[5] =
    {
        float2(0.0, 0.0),
        float2(1.45, 1.45),
        float2(-1.45, 1.45),
        float2(1.45, -1.45),
        float2(-1.45, -1.45)
    };
    AdaptiveFloat cost = 0.0;
    [unroll]
    for (int tap = 0; tap < 5; tap++)
    {
        float2 offset = taps[tap] * pyramidTexel;
        cost += abs(
            CurrentFrame.SampleLevel(
                LinearClamp,
                uv + offset,
                0).r -
            PreviousFrame.SampleLevel(
                LinearClamp,
                previousUv + offset,
                0).r);
    }

    return cost * 0.2;
}

float2 PSMotionCoarse(VertexOutput input) : SV_Target
{
    float2 uv = input.Uv;
    float2 best = float2(0.0, 0.0);
    AdaptiveFloat zeroCost = MotionCost(uv, best);
    [branch]
    if (zeroCost < 0.004)
        return best;

    AdaptiveFloat bestCost = zeroCost;
    float2 temporalSeed = best;
    AdaptiveFloat seedCost = zeroCost;
    [branch]
    if (HistoryScale > 0.0)
    {
        temporalSeed = clamp(MotionVectors.SampleLevel(LinearClamp, uv, 0).xy,
            float2(-96.0, -96.0), float2(96.0, 96.0));
        seedCost = MotionCost(uv, temporalSeed);
        if (seedCost < bestCost)
        {
            bestCost = seedCost;
            best = temporalSeed;
        }
    }
    const float2 directions[8] =
    {
        float2(1.0, 0.0),
        float2(-1.0, 0.0),
        float2(0.0, 1.0),
        float2(0.0, -1.0),
        float2(1.0, 1.0),
        float2(-1.0, 1.0),
        float2(1.0, -1.0),
        float2(-1.0, -1.0)
    };
    [branch]
    if (bestCost > MotionSearchEarlyOut)
    {
        [unroll]
        for (int axis = 0; axis < 4; axis++)
        {
            const float distances[6] = { 8.0, 12.0, 16.0, 24.0, 32.0, 48.0 };
            [unroll]
            for (int step = 0; step < 6; step++)
            {
                float2 candidate = directions[axis] * distances[step];
                AdaptiveFloat cost = MotionCost(uv, candidate);
                if (cost < bestCost)
                {
                    best = candidate;
                    bestCost = cost;
                }
            }
        }
    }
    const float steps[3] = { 16.0, 48.0, 6.0 };
    [branch]
    if (bestCost > MotionSearchEarlyOut)
    {
        [unroll]
        for (int stepIndex = 0; stepIndex < 3; stepIndex++)
        {
            float2 stepBest = best;
            [unroll]
            for (int direction = 0; direction < 8; direction++)
            {
                float2 candidate =
                    best +
                    directions[direction] * steps[stepIndex];
                AdaptiveFloat cost = MotionCost(uv, candidate);
                if (cost < bestCost)
                {
                    bestCost = cost;
                    stepBest = candidate;
                }
            }

            best = stepBest;
            [branch]
            if (bestCost <= MotionSearchEarlyOut)
                break;
        }
    }

    if (zeroCost - bestCost < 0.004)
        best = float2(0.0, 0.0);

    else if (bestCost > MotionSearchEarlyOut && seedCost < bestCost + 0.006)
        best = lerp(best, temporalSeed, 0.35);
    return best;
}

float2 PSMotionEstimate(VertexOutput input) : SV_Target
{
    float2 uv = input.Uv;
    float2 best = float2(0.0, 0.0);
    AdaptiveFloat zeroCost = MotionCost(uv, best);
    [branch]
    if (zeroCost < 0.004)
        return best;

    AdaptiveFloat bestCost = zeroCost;
    float2 coarseSeed =
        clamp(
            MotionVectors.SampleLevel(LinearClamp, uv, 0).xy,
            float2(-96.0, -96.0),
            float2(96.0, 96.0));
    AdaptiveFloat seedCost = MotionCost(uv, coarseSeed);
    if (seedCost < bestCost)
    {
        bestCost = seedCost;
        best = coarseSeed;
    }
    const float2 directions[8] =
    {
        float2(1.0, 0.0),
        float2(-1.0, 0.0),
        float2(0.0, 1.0),
        float2(0.0, -1.0),
        float2(1.0, 1.0),
        float2(-1.0, 1.0),
        float2(1.0, -1.0),
        float2(-1.0, -1.0)
    };
    const float steps[2] = { 5.0, 1.5 };
    [branch]
    if (bestCost > MotionSearchEarlyOut)
    {
        [unroll]
        for (int stepIndex = 0; stepIndex < 2; stepIndex++)
        {
            float2 stepBest = best;
            [unroll]
            for (int direction = 0; direction < 8; direction++)
            {
                float2 candidate =
                    best +
                    directions[direction] * steps[stepIndex];
                AdaptiveFloat cost = MotionCost(uv, candidate);
                if (cost < bestCost)
                {
                    bestCost = cost;
                    stepBest = candidate;
                }
            }

            best = stepBest;
            [branch]
            if (bestCost <= MotionSearchEarlyOut)
                break;
        }
    }

    if (zeroCost - bestCost < 0.004)
        best = float2(0.0, 0.0);
    else if (bestCost > MotionSearchEarlyOut && seedCost < bestCost + 0.006)
        best = lerp(best, coarseSeed, 0.35);
    return best;
}

float4 PSMotionFilter(VertexOutput input) : SV_Target
{
    float2 uv = input.Uv;
    float2 motionTexel = 1.0 / OutputSize;
    AdaptiveFloat zeroCost = MotionCost(uv, float2(0.0, 0.0));
    [branch]
    if (zeroCost < 0.004)
        return float4(0.0, 0.0, saturate(1.0 - zeroCost * 6.0), 0.0);
    float2 best = float2(0.0, 0.0);
    AdaptiveFloat bestCost = zeroCost;
    float2 centreFlow = MotionVectors.Load(int3(input.Position.xy, 0)).xy;
    AdaptiveFloat centreCost = MotionCost(uv, centreFlow);
    if (centreCost < bestCost)
    {
        best = centreFlow;
        bestCost = centreCost;
    }
    [branch]
    if (bestCost <= MotionSearchEarlyOut && zeroCost - bestCost >= 0.004)
        return float4(best, saturate(1.0 - bestCost * 6.0), 0.0);

    const float2 filterOffsets[4] =
    {
        float2(1.0, 0.0),
        float2(-1.0, 0.0),
        float2(0.0, 1.0),
        float2(0.0, -1.0)
    };
    [unroll]
    for (int tap = 0; tap < 4; tap++)
    {
        float2 candidate =
            MotionVectors.SampleLevel(
                LinearClamp,
                saturate(uv + filterOffsets[tap] * motionTexel),
                0).xy;
        AdaptiveFloat cost = MotionCost(uv, candidate);
        if (cost < bestCost)
        {
            bestCost = cost;
            best = candidate;
        }
    }

    if (zeroCost - bestCost < 0.004)
    {
        best = float2(0.0, 0.0);
        bestCost = zeroCost;
    }
    AdaptiveFloat matchQuality =
        saturate(1.0 - bestCost * 6.0);

    return float4(best, matchQuality, 0.0);
}

#if FRAME_BLEND_PASS
AdaptiveFloat3 InterpolateFrame(VertexOutput input)
{
    float2 uv = input.Uv;
    AdaptiveFloat phase = saturate(PhaseOrGain - 1.0);
    float4 motion = MotionVectors.SampleLevel(LinearClamp, uv, 0);
    int3 pixel = int3(input.Position.xy, 0);
    AdaptiveFloat3 before = PreviousFrame.Load(pixel).rgb;
    AdaptiveFloat3 after = CurrentFrame.Load(pixel).rgb;
    AdaptiveFloat3 difference = abs(after - before);
    AdaptiveFloat change = max(difference.r, max(difference.g, difference.b));
    AdaptiveFloat stationary = saturate(1.30 - change * 22.0);
    AdaptiveFloat beforePeak = max(before.r, max(before.g, before.b));
    AdaptiveFloat afterPeak = max(after.r, max(after.g, after.b));
    AdaptiveFloat2 gradient = AdaptiveFloat2(ddx(beforePeak), ddy(beforePeak));
    AdaptiveFloat2 nextGradient = AdaptiveFloat2(ddx(afterPeak), ddy(afterPeak));
    [branch]
    if (all(motion.xy == 0.0))
        return lerp(before, after, phase);
    AdaptiveFloat aligned = saturate(dot(gradient, nextGradient) * 48.0 - change * 2.0);
    float2 delta = motion.xy * TexelSize;
    float2 previousUv = uv - delta * phase;
    AdaptiveFloat3 previous = SamplePreviousDirect(previousUv);
    AdaptiveFloat3 current = SampleCurrentDirect(previousUv + delta);
#if MIXED_PRECISION
    min16float2 rg = lerp((min16float2)previous.rg, (min16float2)current.rg, (min16float)phase);
    AdaptiveFloat3 warped = float3(rg, lerp(previous.b, current.b, phase));
#else
    AdaptiveFloat3 warped = lerp(previous, current, phase);
#endif
    AdaptiveFloat3 error = abs(current - previous);
    AdaptiveFloat disagreement = max(error.r, max(error.g, error.b));
    AdaptiveFloat fastMotion = saturate((dot(motion.xy, motion.xy) - 144.0) / 256.0);
    AdaptiveFloat margin = 1.008 - fastMotion * saturate(disagreement * 42.0);
    stationary *= saturate(0.16 + disagreement * 48.0 + aligned * 1.5);
    stationary = max(stationary, aligned * fastMotion * saturate(1.9 - change * 4.0));
#if !FG_LITE
    AdaptiveFloat mismatch = disagreement - change;

    AdaptiveFloat reject = saturate(disagreement * 6.0 - 0.24 + (1.0 - motion.z) * 0.35);
    reject *= saturate(1.0 + mismatch * 7.0);
    reject = max(reject, max(stationary, saturate(mismatch * 8.0)));
#else
    AdaptiveFloat reject = max(stationary, saturate((disagreement - change) * 8.0));
#endif
    AdaptiveFloat3 low = min(before, after);
    AdaptiveFloat3 high = max(before, after);
    warped = clamp(warped, low - margin, high + margin);
    warped = lerp(warped, lerp(before, after, phase), reject);
    return warped;
}

float4 PSFrameBlend(VertexOutput input) : SV_Target
{
    return float4(InterpolateFrame(input), 1.0);
}

#endif

float4 PSPresent(VertexOutput input) : SV_Target
{
    return CurrentFrame.Load(int3(input.Position.xy, 0));
}

void SampleDiagonals(float2 uv, bool performance, out AdaptiveFloat3 centre,
    out AdaptiveFloat3 nw, out AdaptiveFloat3 se, out AdaptiveFloat3 sw, out AdaptiveFloat3 ne,
    out AdaptiveFloat3 minimumColour, out AdaptiveFloat3 maximumColour, out AdaptiveFloat detailReferenceLuma)
{
    float2 baseUv = uv;
    float2 stepUv = 0.70 * TexelSize;
    float2 other = float2(stepUv.x, -stepUv.y);
    centre = CurrentFrame.SampleLevel(LinearClamp, baseUv, 0).rgb;
    nw = CurrentFrame.SampleLevel(LinearClamp, baseUv - stepUv, 0).rgb;
    se = CurrentFrame.SampleLevel(LinearClamp, baseUv + stepUv, 0).rgb;
    sw = CurrentFrame.SampleLevel(LinearClamp, baseUv - other, 0).rgb;
    ne = CurrentFrame.SampleLevel(LinearClamp, baseUv + other, 0).rgb;
    minimumColour = min(centre, min(min(nw, se), min(sw, ne)));
    maximumColour = max(centre, max(max(nw, se), max(sw, ne)));
    AdaptiveFloat a = abs(Luma(nw) - Luma(se));
    AdaptiveFloat b = abs(Luma(sw) - Luma(ne));
    AdaptiveFloat weight = saturate((max(a, b) - 1.8 * min(a, b)) * 2.5);
    AdaptiveFloat3 firstPair = nw + se;
    AdaptiveFloat3 secondPair = sw + ne;
    AdaptiveFloat3 tangent = a < b ? firstPair : secondPair;
    AdaptiveFloat3 average = (firstPair + secondPair) * 0.25;
    detailReferenceLuma = lerp(Luma(average), Luma(tangent) * 0.5, weight * 0.56);
    AdaptiveFloat3 detail = centre - average;
    AdaptiveFloat peak = saturate((abs(Luma(detail)) - max(a, b) - 0.065) * 3.4);
#if MIXED_PRECISION
    min16float2 gains = min16float2(0.32, 0.0) + min16float2(-0.36, 0.56) * min16float2(peak, weight);
    AdaptiveFloat3 correction = detail * gains.x + (tangent * 0.5 - centre) * gains.y;
#else
    AdaptiveFloat3 correction = detail * (0.32 - 0.36 * peak) + (tangent * 0.5 - centre) * (weight * 0.56);
#endif
    AdaptiveFloat3 reconstructed = centre + ReconstructionStrength * correction;
    if (performance)
    {
        AdaptiveFloat detailLuma = Luma(detail);
        AdaptiveFloat gain = PhaseOrGain * (2.0 - saturate(abs(detailLuma) * 2.5));
        reconstructed += lerp(detailLuma.xxx, detail, 0.22) * gain;
    }
    centre = clamp(reconstructed, minimumColour, maximumColour);
}

float4 ComputePerformanceColour(VertexOutput input)
{
    float2 uv;
    if (!TryMapContentUv(input.Uv, uv))
        return float4(0.0, 0.0, 0.0, 1.0);
    AdaptiveFloat3 centre, nw, se, sw, ne, minimumColour, maximumColour;
    AdaptiveFloat detailReferenceLuma;
    SampleDiagonals(uv, true, centre, nw, se, sw, ne, minimumColour, maximumColour, detailReferenceLuma);
    return float4(centre, 1.0);
}

float4 PSPerformance(VertexOutput input) : SV_Target
{
    return ComputePerformanceColour(input);
}

struct DualTargetOutput
{
    float4 Upscaled : SV_Target0;
    float4 Display : SV_Target1;
};

DualTargetOutput PSPerformanceDual(VertexOutput input)
{
    float4 colour = ComputePerformanceColour(input);
    DualTargetOutput output;
    output.Upscaled = colour;
    output.Display = colour;
    return output;
}

AdaptiveFloat3 SampleMotionHistory(float2 uv, float2 motion)
{
    float2 fraction = frac(motion);
    float2 phaseOffset = fraction * (1.0 - fraction) * (fraction - 0.5);
    float2 historyUv = uv - (motion + phaseOffset) / OutputSize;
    return PreviousFrame.SampleLevel(LinearClamp, historyUv, 0).rgb;
}

struct ResolveOutput
{
    float4 History : SV_Target0;
    float4 Display : SV_Target1;
};

AdaptiveFloat3 ClipTemporalHistory(
    AdaptiveFloat3 centre, AdaptiveFloat3 north, AdaptiveFloat3 south,
    AdaptiveFloat3 west, AdaptiveFloat3 east, AdaptiveFloat3 historyWarped,
    out AdaptiveFloat3 centreHistory)
{
    centreHistory = ToHistorySpace(centre);
    AdaptiveFloat3 northDelta = ToHistorySpace(north - centre);
    AdaptiveFloat3 southDelta = ToHistorySpace(south - centre);
    AdaptiveFloat3 westDelta = ToHistorySpace(west - centre);
    AdaptiveFloat3 eastDelta = ToHistorySpace(east - centre);
    AdaptiveFloat3 meanDelta =
        ((northDelta + southDelta) + (westDelta + eastDelta)) / 6.0;
    AdaptiveFloat3 historyMean = centreHistory + meanDelta;
    AdaptiveFloat3 deltaMoment =
        (northDelta * northDelta + southDelta * southDelta +
         westDelta * westDelta + eastDelta * eastDelta) / 6.0;
    AdaptiveFloat3 historyDeviation = (AdaptiveFloat3)sqrt(max(
        (float3)deltaMoment - (float3)meanDelta * (float3)meanDelta, 0.000002));
    AdaptiveFloat3 historyExtent =
        historyDeviation * AdaptiveFloat3(1.3, 1.08, 1.08) +
        AdaptiveFloat3(0.002, 0.001, 0.001);
    return clamp(
        ToHistorySpace(historyWarped),
        historyMean - historyExtent,
        historyMean + historyExtent);
}

ResolveOutput PSQualityTemporalResolve(VertexOutput input)
{
    float2 halfTexel = 0.58 / SourceSize;
    AdaptiveFloat3 centre =
        CurrentFrame.SampleLevel(LinearClamp, input.Uv, 0).rgb;
    AdaptiveFloat3 north =
        CurrentFrame.SampleLevel(
            LinearClamp,
            input.Uv - float2(0.0, halfTexel.y),
            0).rgb;
    AdaptiveFloat3 south =
        CurrentFrame.SampleLevel(
            LinearClamp,
            input.Uv + float2(0.0, halfTexel.y),
            0).rgb;
    AdaptiveFloat3 west =
        CurrentFrame.SampleLevel(
            LinearClamp,
            input.Uv - float2(halfTexel.x, 0.0),
            0).rgb;
    AdaptiveFloat3 east =
        CurrentFrame.SampleLevel(
            LinearClamp,
            input.Uv + float2(halfTexel.x, 0.0),
            0).rgb;

    AdaptiveFloat3 minimumColour =
        min(
            centre,
            min(
                min(north, south),
                min(west, east)));
    AdaptiveFloat3 maximumColour =
        max(
            centre,
            max(
                max(north, south),
                max(west, east)));
    AdaptiveFloat centreLuma = Luma(centre);
    AdaptiveFloat northLuma = Luma(north);
    AdaptiveFloat southLuma = Luma(south);
    AdaptiveFloat westLuma = Luma(west);
    AdaptiveFloat eastLuma = Luma(east);
    AdaptiveFloat3 resolved = centre;
    AdaptiveFloat temporalConfidence = 0.0;
    if (HistoryScale > 0.0)
    {
        AdaptiveFloat3 previousCentre =
            PreviousFrame.SampleLevel(
                LinearClamp,
                input.Uv,
                0).rgb;
        AdaptiveFloat previousLuma =
            Luma(previousCentre);
        AdaptiveFloat averageLuma =
            (centreLuma + previousLuma) * 0.5;
        float2 motionGradient =
            float2(
                ddx(averageLuma),
                ddy(averageLuma));
        AdaptiveFloat temporalLuma =
            centreLuma - previousLuma;
        float motionEnergy =
            dot(motionGradient, motionGradient) + 0.0003;
        float2 motion =
            clamp(
                -temporalLuma *
                motionGradient /
                motionEnergy,
                float2(-2.2, -2.2),
                float2(2.2, 2.2));
        AdaptiveFloat3 previousWarped = SampleMotionHistory(input.Uv, motion);
        AdaptiveFloat3 centreHistory;
        AdaptiveFloat3 clippedHistory = ClipTemporalHistory(
            centre, north, south, west, east, previousWarped, centreHistory);
        AdaptiveFloat3 clampedPrevious =
            clamp(
                FromHistorySpace(clippedHistory),
                minimumColour,
                maximumColour);
        AdaptiveFloat3 temporalDifference =
            abs(centre - clampedPrevious);
        AdaptiveFloat maximumDifference =
            max(
                temporalDifference.r,
                max(
                    temporalDifference.g,
                    temporalDifference.b));
        AdaptiveFloat localLumaRange =
            max(
                centreLuma,
                max(
                    max(northLuma, southLuma),
                    max(westLuma, eastLuma))) -
            min(
                centreLuma,
                min(
                    min(northLuma, southLuma),
                    min(westLuma, eastLuma)));
        AdaptiveFloat normalisedDifference =
            abs(
                centreLuma -
                Luma(clampedPrevious)) /
            (localLumaRange + 0.02);
        AdaptiveFloat motionLength =
            (AdaptiveFloat)length(motion);
        AdaptiveFloat2 chromaDifference =
            abs(
                centreHistory.yz -
                clippedHistory.yz);
        AdaptiveFloat chromaChange =
            max(
                chromaDifference.x,
                chromaDifference.y);
        AdaptiveFloat flowDivergence =
            (AdaptiveFloat)saturate(
                (
                    abs(ddx(motion.x)) +
                    abs(ddy(motion.y))
                ) *
                0.18);
        AdaptiveFloat reactive =
            saturate(
                normalisedDifference * 0.72 +
                maximumDifference * 2.0 +
                chromaChange * 1.5 +
                motionLength * 0.012 +
                flowDivergence * 0.12);
        AdaptiveFloat stability =
            1.0 - reactive;
        temporalConfidence =
            stability *
            stability;

        AdaptiveFloat intervalScale =
            (AdaptiveFloat)HistoryScale;
        AdaptiveFloat baseRetention =
            pow(
                lerp(
                    0.85,
                    0.4,
                    saturate(localLumaRange * 3.2)),
                intervalScale);
        AdaptiveFloat historyWeight =
            temporalConfidence *
            baseRetention *
            lerp(
                0.7,
                1.0,
                stability);
        resolved =
            centre +
            (clampedPrevious - centre) *
            historyWeight;
    }
    AdaptiveFloat gradientX =
        abs(eastLuma - westLuma);
    AdaptiveFloat gradientY =
        abs(southLuma - northLuma);
    AdaptiveFloat gradientSum =
        gradientX + gradientY;
    AdaptiveFloat edgeAxis =
        gradientX / (gradientSum + 0.0001);
    AdaptiveFloat horizontalLuma =
        (westLuma + eastLuma) * 0.5;
    AdaptiveFloat verticalLuma =
        (northLuma + southLuma) * 0.5;
    AdaptiveFloat tangentLuma =
        lerp(
            horizontalLuma,
            verticalLuma,
            edgeAxis);
    AdaptiveFloat3 neighbourhood =
        (north + south + west + east) * 0.25;
    AdaptiveFloat neighbourhoodLuma =
        (horizontalLuma + verticalLuma) * 0.5;
    AdaptiveFloat edgeStrength =
        saturate(gradientSum * 2.2);
    AdaptiveFloat detailReferenceLuma =
        lerp(
            neighbourhoodLuma,
            tangentLuma,
            edgeStrength * 0.56);
    AdaptiveFloat localMinimumLuma =
        min(
            centreLuma,
            min(
                min(northLuma, southLuma),
                min(westLuma, eastLuma)));
    AdaptiveFloat localMaximumLuma =
        max(
            centreLuma,
            max(
                max(northLuma, southLuma),
                max(westLuma, eastLuma)));
    AdaptiveFloat localRange =
        localMaximumLuma - localMinimumLuma;
    AdaptiveFloat ringingProtection =
        1.0 - saturate(
            abs(centreLuma - detailReferenceLuma) /
            (localRange + 0.015));
    AdaptiveFloat upscaleRatio =
        (AdaptiveFloat)min(
            OutputSize.x / SourceSize.x,
            OutputSize.y / SourceSize.y);
    AdaptiveFloat upscalePressure =
        saturate((upscaleRatio - 1.0) * 1.5);
    AdaptiveFloat detailGain =
        lerp(0.07, 0.17, Sharpness) *
        lerp(0.9, 1.15, upscalePressure) *
        lerp(0.7, 1.0, ringingProtection);
    AdaptiveFloat resolvedLuma =
        Luma(resolved);
    AdaptiveFloat targetLuma =
        max(
            0.0,
            resolvedLuma +
            (centreLuma - detailReferenceLuma) *
            detailGain +
            (centreLuma - resolvedLuma) *
            temporalConfidence *
            0.28);
    AdaptiveFloat lumaScale =
        clamp(
            (targetLuma + 0.0005) /
            (resolvedLuma + 0.0005),
            0.82,
            1.2);
    AdaptiveFloat3 chromaDetail =
        centre - neighbourhood;
    AdaptiveFloat3 chromaResidual =
        chromaDetail -
        Luma(chromaDetail).xxx;
    AdaptiveFloat3 sharpened =
        resolved * lumaScale +
        chromaResidual *
        Sharpness *
        0.015;
    AdaptiveFloat3 allowance =
        (maximumColour - minimumColour) *
        lerp(0.025, 0.065, ringingProtection) +
        0.00075;
    AdaptiveFloat3 accumulated =
        clamp(
            sharpened,
            minimumColour - allowance,
            maximumColour + allowance);

    ResolveOutput output;
    output.History = float4(accumulated, 1.0);

    AdaptiveFloat accumulatedLuma = Luma(accumulated);
    AdaptiveFloat highFrequency =
        centreLuma - detailReferenceLuma;
    AdaptiveFloat featureStrength =
        saturate(
            localRange /
            (centreLuma * 0.18 + 0.018));
    AdaptiveFloat flatRegionProtection =
        saturate((localRange - 0.007) * 62.5);
    AdaptiveFloat peakProtection =
        1.0 -
        saturate(
            abs(highFrequency) /
            (localRange * 0.72 + 0.008));
    AdaptiveFloat contrastProtection =
        rsqrt(1.0 + localRange * 5.5);
    AdaptiveFloat displayGain =
        lerp(0.17, 0.46, Sharpness) *
        lerp(0.68, 1.0, featureStrength) *
        lerp(0.35, 1.0, flatRegionProtection) *
        lerp(0.58, 1.0, peakProtection) *
        contrastProtection;
    AdaptiveFloat displayTargetLuma =
        max(
            0.0,
            accumulatedLuma +
            highFrequency * displayGain);
    AdaptiveFloat displayScale =
        clamp(
            (displayTargetLuma + 0.0005) /
            (accumulatedLuma + 0.0005),
            0.86,
            1.16);
    AdaptiveFloat3 displayRefined =
        accumulated * displayScale +
        chromaResidual * displayGain * 0.16;
    AdaptiveFloat3 displayAllowance =
        (maximumColour - minimumColour) *
        lerp(0.009, 0.023, peakProtection) +
        0.0006;
    output.Display = float4(
        clamp(
            displayRefined,
            minimumColour - displayAllowance,
            maximumColour + displayAllowance),
        1.0);
    return output;
}

ResolveOutput PSQualitySingle(VertexOutput input)
{
    ResolveOutput output;
    float2 uv;
    if (!TryMapContentUv(input.Uv, uv))
    {
        output.History = float4(0.0, 0.0, 0.0, 1.0);
        output.Display = float4(0.0, 0.0, 0.0, 1.0);
        return output;
    }

    AdaptiveFloat3 centre, nw, se, sw, ne, minimumColour, maximumColour;
    AdaptiveFloat detailReferenceLuma;
    SampleDiagonals(uv, false, centre, nw, se, sw, ne, minimumColour, maximumColour, detailReferenceLuma);
    AdaptiveFloat centreLuma = Luma(centre);
    AdaptiveFloat nwLuma = Luma(nw);
    AdaptiveFloat seLuma = Luma(se);
    AdaptiveFloat swLuma = Luma(sw);
    AdaptiveFloat neLuma = Luma(ne);
    AdaptiveFloat3 neighbourhood = ((nw + se) + (sw + ne)) * 0.25;
    AdaptiveFloat localMinimumLuma =
        min(centreLuma, min(min(nwLuma, seLuma), min(swLuma, neLuma)));
    AdaptiveFloat localMaximumLuma =
        max(centreLuma, max(max(nwLuma, seLuma), max(swLuma, neLuma)));
    AdaptiveFloat localRange =
        localMaximumLuma - localMinimumLuma;

    AdaptiveFloat3 resolved = centre;
    AdaptiveFloat temporalConfidence = 0.0;
    if (HistoryScale > 0.0)
    {
        AdaptiveFloat3 historyCentre =
            PreviousFrame.Load(int3(input.Position.xy, 0)).rgb;
        AdaptiveFloat historyLuma = Luma(historyCentre);
        AdaptiveFloat averageLuma =
            (centreLuma + historyLuma) * 0.5;
        float2 motionGradient =
            float2(ddx(averageLuma), ddy(averageLuma));
        AdaptiveFloat temporalLuma = centreLuma - historyLuma;
        float motionEnergy =
            dot(motionGradient, motionGradient) + 0.0003;
        float2 motion =
            clamp(
                -(float)temporalLuma * motionGradient / motionEnergy,
                float2(-2.2, -2.2),
                float2(2.2, 2.2));
        AdaptiveFloat3 historyWarped = SampleMotionHistory(input.Uv, motion);

        AdaptiveFloat3 centreHistory;
        AdaptiveFloat3 clippedHistory = ClipTemporalHistory(
            centre, nw, se, sw, ne, historyWarped, centreHistory);
        AdaptiveFloat3 clampedPrevious =
            clamp(
                FromHistorySpace(clippedHistory),
                minimumColour,
                maximumColour);
        AdaptiveFloat3 temporalDifference =
            abs(centre - clampedPrevious);
        AdaptiveFloat maximumDifference =
            max(
                temporalDifference.r,
                max(temporalDifference.g, temporalDifference.b));
        AdaptiveFloat normalisedDifference =
            abs(centreLuma - Luma(clampedPrevious)) /
            (localRange + 0.02);
        AdaptiveFloat motionLength =
            (AdaptiveFloat)length(motion);
        AdaptiveFloat2 chromaDifference =
            abs(centreHistory.yz - clippedHistory.yz);
        AdaptiveFloat chromaChange =
            max(chromaDifference.x, chromaDifference.y);
        AdaptiveFloat flowDivergence =
            (AdaptiveFloat)saturate((abs(ddx(motion.x)) + abs(ddy(motion.y))) * 0.18);
        AdaptiveFloat reactive =
            saturate(
                normalisedDifference * 0.72 +
                maximumDifference * 2.0 +
                chromaChange * 1.5 +
                motionLength * 0.012 +
                flowDivergence * 0.12);
        AdaptiveFloat stability = 1.0 - reactive;
        temporalConfidence = stability * stability;
        AdaptiveFloat intervalScale =
            (AdaptiveFloat)HistoryScale;
        AdaptiveFloat baseRetention =
            pow(lerp(0.85, 0.30, saturate(localRange * 3.2)), intervalScale);
        AdaptiveFloat historyWeight =
            temporalConfidence * baseRetention * lerp(0.7, 1.0, stability);
        resolved = centre + (clampedPrevious - centre) * historyWeight;
    }

    output.History = float4(resolved, 1.0);
    AdaptiveFloat highFrequency = centreLuma - detailReferenceLuma;
    AdaptiveFloat peakProtection = 1.0 - saturate(abs(highFrequency) / (localRange * 0.72 + 0.008));
    AdaptiveFloat flatProtection = saturate((localRange - 0.007) * 62.5);
    AdaptiveFloat transientPeak = saturate((abs(highFrequency) - 0.04) * 3.0) * (1.0 - temporalConfidence);
    AdaptiveFloat displayGain = PhaseOrGain +
        lerp(0.20, 0.53, Sharpness) * lerp(0.24, 1.0, flatProtection) *
        rsqrt(1.0 + localRange * 5.5) * (1.0 - transientPeak * 0.65);
    displayGain *= lerp(0.64, 1.0, peakProtection);
    AdaptiveFloat resolvedLuma = Luma(resolved);
    AdaptiveFloat boost = highFrequency * displayGain +
        (centreLuma - resolvedLuma) * temporalConfidence * 0.28;
    AdaptiveFloat scale = clamp(boost / (resolvedLuma + 0.0005), -0.31, 0.35);
    AdaptiveFloat3 detail = centre - neighbourhood;
    AdaptiveFloat3 displayRefined = resolved + resolved * scale +
        (detail - Luma(detail).xxx) * (displayGain * 0.12);
    AdaptiveFloat3 displayAllowance =
        (maximumColour - minimumColour) *
        lerp(0.009, 0.023, peakProtection) + 0.0006;
    output.Display = float4(
        clamp(
            displayRefined,
            minimumColour - displayAllowance,
            maximumColour + displayAllowance),
        1.0);
    return output;
}

struct DirectQualityOutput
{
    float4 History : SV_Target0;
    float4 Upscaled : SV_Target1;
    float4 Display : SV_Target2;
};

DirectQualityOutput PSQualityDirect(VertexOutput input)
{
    ResolveOutput resolved = PSQualitySingle(input);
    DirectQualityOutput output;
    output.History = resolved.History;
    output.Upscaled = resolved.Display;
    output.Display = resolved.Display;
    return output;
}

float4 PSQualityTemporalResolveSingle(VertexOutput input) : SV_Target
{
    return PSQualityTemporalResolve(input).History;
}

float4 PSQualityPostSpatial(VertexOutput input) : SV_Target
{
    float2 texel = TexelSize;
    AdaptiveFloat3 centre =
        CurrentFrame.SampleLevel(LinearClamp, input.Uv, 0).rgb;
    AdaptiveFloat3 north =
        CurrentFrame.SampleLevel(
            LinearClamp,
            input.Uv - float2(0.0, texel.y),
            0).rgb;
    AdaptiveFloat3 south =
        CurrentFrame.SampleLevel(
            LinearClamp,
            input.Uv + float2(0.0, texel.y),
            0).rgb;
    AdaptiveFloat3 west =
        CurrentFrame.SampleLevel(
            LinearClamp,
            input.Uv - float2(texel.x, 0.0),
            0).rgb;
    AdaptiveFloat3 east =
        CurrentFrame.SampleLevel(
            LinearClamp,
            input.Uv + float2(texel.x, 0.0),
            0).rgb;

    AdaptiveFloat3 reconstructionAverage =
        (north + south + west + east) * 0.25;

    AdaptiveFloat centreLuma = Luma(centre);
    AdaptiveFloat northLuma = Luma(north);
    AdaptiveFloat southLuma = Luma(south);
    AdaptiveFloat westLuma = Luma(west);
    AdaptiveFloat eastLuma = Luma(east);
    AdaptiveFloat localMinimumLuma =
        min(
            centreLuma,
            min(
                min(northLuma, southLuma),
                min(westLuma, eastLuma)));
    AdaptiveFloat localMaximumLuma =
        max(
            centreLuma,
            max(
                max(northLuma, southLuma),
                max(westLuma, eastLuma)));
    AdaptiveFloat localRange =
        localMaximumLuma - localMinimumLuma;
    AdaptiveFloat reconstructionLuma =
        Luma(reconstructionAverage);
    AdaptiveFloat highFrequency =
        centreLuma - reconstructionLuma;

    AdaptiveFloat cardinalRange =
        max(
            max(abs(centreLuma - northLuma), abs(centreLuma - southLuma)),
            max(abs(centreLuma - westLuma), abs(centreLuma - eastLuma)));
    AdaptiveFloat featureStrength =
        saturate(
            cardinalRange /
            (centreLuma * 0.18 + 0.018));
    AdaptiveFloat flatRegionProtection =
        saturate((localRange - 0.007) * 62.5);
    AdaptiveFloat peakProtection =
        1.0 -
        saturate(
            abs(highFrequency) /
            (localRange * 0.72 + 0.008));
    AdaptiveFloat contrastProtection =
        rsqrt(1.0 + localRange * 5.5);
    AdaptiveFloat detailGain =
        PhaseOrGain *
        lerp(0.68, 1.0, featureStrength) *
        lerp(0.35, 1.0, flatRegionProtection) *
        lerp(0.58, 1.0, peakProtection) *
        contrastProtection;

    AdaptiveFloat targetLuma =
        max(
            0.0,
            centreLuma +
            highFrequency *
            detailGain);
    AdaptiveFloat lumaScale =
        clamp(
            (targetLuma + 0.0005) /
            (centreLuma + 0.0005),
            0.86,
            1.16);
    AdaptiveFloat3 colourDetail =
        centre - reconstructionAverage;
    AdaptiveFloat3 chromaDetail =
        colourDetail - Luma(colourDetail).xxx;
    AdaptiveFloat3 refined =
        centre * lumaScale +
        chromaDetail *
        detailGain *
        0.16;

    AdaptiveFloat3 localMinimumColour =
        min(
            centre,
            min(
                min(north, south),
                min(west, east)));
    AdaptiveFloat3 localMaximumColour =
        max(
            centre,
            max(
                max(north, south),
                max(west, east)));
    AdaptiveFloat3 allowance =
        (localMaximumColour - localMinimumColour) *
        lerp(0.009, 0.023, peakProtection) +
        0.0006;
    return float4(
        clamp(
            refined,
            localMinimumColour - allowance,
            localMaximumColour + allowance),
        1.0);
}
