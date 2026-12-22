type Profile = { crest: number; reach: number; elevation: number };
type Band = Map<number, { sum: number; count: number }>;
const bandWidth = 8;
const sections = new WeakMap<ReadonlyMap<number, Profile>, [number, number][]>();
const step = 2;
const fitCache = new WeakMap<readonly number[], Map<string, ReadonlyMap<number, Profile>>>();

const stationIndexes = new WeakMap<readonly number[], Map<number, number[]>>();

export function* prepareTerrainStationIndex(samples: readonly number[]) {
    if (stationIndexes.has(samples)) return;
    const index = new Map<number, number[]>();
    for (let offset = 0; offset < samples.length; offset += 4) {
        if (offset % 1024 === 0) yield;
        const bucket = Math.floor(samples[offset] / bandWidth);
        const existing = index.get(bucket);
        if (existing) existing.push(offset);
        else index.set(bucket, [offset]);
    }
    stationIndexes.set(samples, index);
}

export function* terrainSampleOffsets(samples: readonly number[], start: number, end: number) {
    const index = stationIndexes.get(samples);
    if (!index) {
        for (let offset = 0; offset < samples.length; offset += 4) yield offset;
        return;
    }
    for (let bucket = Math.floor(start / bandWidth); bucket < Math.ceil(end / bandWidth); bucket++) {
        const offsets = index.get(bucket);
        if (offsets) yield* offsets;
    }
}

function readBands(samples: readonly number[], start: number, end: number) {
    const bands = new Map<number, Band>();
    for (const i of terrainSampleOffsets(samples, start, end)) {
        const station = samples[i], inset = samples[i + 1], height = samples[i + 2];
        if (station < start || station >= end || !Number.isFinite(height)) continue;
        const band = Math.floor((station - start) / bandWidth);
        const slots = bands.get(band) ?? new Map();
        const slot = Math.round(inset / step);
        const current = slots.get(slot) ?? { sum: 0, count: 0 };
        current.sum += height;
        current.count++;
        slots.set(slot, current);
        bands.set(band, slots);
    }
    return bands;
}

function readCrest(band: Band, limit: number) {
    const height = (slot: number) => {
        const exact = band.get(slot);
        if (exact) return exact.sum / exact.count;
        for (let low = 1; low <= 2; low++) {
            const before = band.get(slot - low);
            if (!before) continue;
            for (let high = 1; high <= 2; high++) {
                const after = band.get(slot + high);
                if (after) return (before.sum / before.count * high + after.sum / after.count * low) / (low + high);
            }
        }
        return undefined;
    };
    const rim = height(0);
    if (rim === undefined) return;
    const max = Math.floor(limit / step);
    let crest = 0;
    for (let slot = 2; slot + 4 < max; slot++) {
        const top = height(slot), behind = height(slot + 2), plateau = height(slot + 4);
        const front = height(slot - 2);
        if (top !== undefined && behind !== undefined && plateau !== undefined && front !== undefined &&
            top - rim >= 1 && top - front >= .65 &&
            Math.abs(top - behind) <= .65 && Math.abs(top - plateau) <= 1) {
            crest = slot;
            break;
        }
    }
    if (!crest) return;
    return { height, crest, max };
}

const outwardCache = new WeakMap<readonly number[], Map<string, ReturnType<typeof outwardSection>>>();
function outwardSection(samples: readonly number[], start: number, end: number, ratio: number, limit: number) {
    const middle = (start + end) / 2;
    const band = readBands(samples, Math.max(start, middle - 4), Math.min(end, middle + 4)).get(0);
    const measured = band && readCrest(band, limit);
    if (!measured) return;
    const { crest, height, max } = measured;
    const inset = crest * step, top = height(crest)!;
    const rimHeight = top - inset / ratio;
    const section: [number, number][] = [];
    let reach = 0;
    for (let slot = max; slot >= -max; slot--) {
        const h = height(slot);
        if (h === undefined) continue;
        const distance = -slot * step;
        section.push([distance, h]);
        if (distance <= 0 || reach) continue;
        const previous = height(slot + 1);
        if (previous === undefined) continue;
        const a = rimHeight - (distance - step) / ratio - previous;
        const b = rimHeight - distance / ratio - h;
        if (a > 0 && b <= 0) reach = distance - step + step * a / (a - b);
    }
    return { inset, top, rimHeight, reach, section };
}
export function outwardCrest(samples: readonly number[], start: number, end: number, ratio: number, limit: number) {
    let cache = outwardCache.get(samples);
    if (!cache) outwardCache.set(samples, cache = new Map());
    const key = [start, end, ratio, limit].join("/");
    if (!cache.has(key)) {
        if (cache.size >= 256) cache.clear();
        cache.set(key, outwardSection(samples, start, end, ratio, limit));
    }
    return cache.get(key);
}

function fitProfile(band: Band, ratio: number, limit: number): Profile | undefined {
    const measured = readCrest(band, limit);
    if (!measured) return;
    const { height, crest, max } = measured;

    let best: Profile | undefined, bestError = Infinity;
    for (let span = crest + 2; crest + span <= max; span++) {
        const inside = height(crest + span), outside = height(crest - span);
        if (inside === undefined || outside === undefined) continue;
        const rise = span * step / ratio;
        const insideCenter = inside - rise, outsideCenter = outside + rise;
        const error = Math.abs(insideCenter - outsideCenter);
        // Both ends blend to the sampled surface. Reject a bridge that needs a large end correction.
        if (error > 2 || error >= bestError) continue;
        const center = (insideCenter + outsideCenter) / 2;
        let cut = false, fill = false;
        for (let slot = crest - span + 1; slot < crest + span; slot++) {
            const before = height(slot);
            if (before === undefined) continue;
            const target = center + (slot - crest) * step / ratio;
            if (slot > crest && before - target > .15) cut = true;
            if (slot < 0 && target - before > .15) fill = true;
            if (cut && fill) break;
        }
        if (cut && fill) {
            bestError = error;
            best = { crest: crest * step, reach: span * step, elevation: center };
        }
    }
    return best;
}

export function fitHybridProfiles(samples: readonly number[], start: number, end: number, ratio: number, limit: number) {
    let cache = fitCache.get(samples);
    if (!cache) {
        cache = new Map();
        fitCache.set(samples, cache);
    }
    const key = `${start}/${end}/${ratio}/${limit}`;
    let fitted = cache.get(key);
    if (!fitted) {
        const profiles = new Map<number, Profile>();
        for (const [band, heights] of readBands(samples, start, end)) {
            if (band === Math.floor((end - start) / (2 * bandWidth))) {
                // Store the midpoint's original ground once, alongside the cached fit.
                const section: [number, number][] = [];
                for (const [slot, value] of heights)
                    section.push([-slot * step, value.sum / value.count]);
                sections.set(profiles, section.sort((a, b) => a[0] - b[0]));
            }
            const profile = fitProfile(heights, ratio, limit);
            if (profile) profiles.set(band, profile);
        }
        // Compare the heights of neighboring planes at the same inset. Different
        // crest positions can otherwise produce a notch in a single 8 m band.
        const intercept = (p: Profile) => p.elevation - p.crest / ratio;
        const adjustments = new Map<number, number>();
        for (const [band, p] of profiles) {
            const left = profiles.get(band - 1), right = profiles.get(band + 1);
            if (!left || !right) continue;
            const floor = Math.min(intercept(left), intercept(right)) - .15;
            if (floor > intercept(p)) adjustments.set(band, Math.min(1, floor - intercept(p)));
        }
        for (const [band, lift] of adjustments) profiles.get(band)!.elevation += lift;
        if (cache.size >= 128) cache.delete(cache.keys().next().value!);
        fitted = profiles;
        cache.set(key, fitted);
    }
    const bands = fitted;
    const profiles = [...bands.values()];
    const missing: [number, number][] = [];
    for (let band = 0; band < Math.ceil((end - start) / bandWidth); band++) {
        if (bands.has(band)) continue;
        const from = start + band * bandWidth, to = Math.min(end, from + bandWidth);
        const previous = missing[missing.length - 1];
        if (previous && previous[1] === from) previous[1] = to;
        else missing.push([from, to]);
    }
    return {
        complete: profiles.length > 0 && missing.length === 0,
        section: sections.get(bands),
        missing,
        innerRun: Math.max(0, ...profiles.map(profile => profile.crest + profile.reach)),
        outerRun: Math.max(0, ...profiles.map(profile => profile.reach - profile.crest)),
        at(station: number) {
            const band = (station - start) / bandWidth - .5;
            const index = Math.floor(band), mix = band - index;
            const own = bands.get(Math.floor((station - start) / bandWidth));
            if (!own) return;
            const a = bands.get(index) ?? own, b = bands.get(index + 1) ?? own;
            return {
                crest: a.crest + (b.crest - a.crest) * mix,
                reach: a.reach + (b.reach - a.reach) * mix,
                elevation: a.elevation + (b.elevation - a.elevation) * mix,
            };
        },
    };
}

// Feather the cut into the plateau without reducing the shoulder supporting it.
export function hybridEndBlend(distance: number, span: number, change: number) {
    const linear = Math.max(0, Math.min(1, distance / 3));
    if (change >= 0) return linear;
    // All cuts at one station get the same weight. A depth-dependent weight
    // inverted adjacent heights and left steep pockets at the ends of the cut.
    const width = Math.max(3, Math.min(16, span * .4));
    const t = Math.max(0, Math.min(1, distance / width));
    return Math.min(linear, t * t * (3 - 2 * t));
}

export function hybridHeightChange(before: number, inset: number, ratio: number, profile: Profile) {
    const fromCrest = inset - profile.crest;
    const blend = Math.max(0, Math.min(1, (profile.reach - Math.abs(fromCrest)) / 4));
    const target = profile.elevation + fromCrest / ratio;
    const delta = (target - before) * blend;
    // The crest centers the run, not the cut/fill boundary. A high cell on
    // either side inside the lot must meet the same plane. Never cut offsite.
    if (inset > .05) return delta;
    return inset < -.05 ? Math.max(0, delta) : 0;
}
