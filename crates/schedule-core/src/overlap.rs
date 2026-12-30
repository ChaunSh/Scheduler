use chrono::NaiveTime;
use uuid::Uuid;

#[derive(Debug, Clone)]
pub struct LaneCandidate {
    pub index: usize,
    pub start_time: NaiveTime,
    pub end_time: NaiveTime,
    pub kind_rank: u8,
    pub entity_id: Uuid,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct LaneAssignment {
    pub lane_index: usize,
    pub total_lanes: usize,
}

/// Assigns deterministic `(lane_index, total_lanes)` across overlapping timed items.
///
/// - Back-to-back intervals (`end_a == start_b`) do NOT overlap.
/// - Connected components of overlapping intervals are partitioned independently so a
///   non-overlapping later block stays full-width (`total_lanes = 1`).
/// - Within each connected component, greedy lowest-free-lane assignment reuses freed lanes.
pub fn assign_overlap_lanes(candidates: &[LaneCandidate]) -> Vec<(usize, LaneAssignment)> {
    if candidates.is_empty() {
        return Vec::new();
    }

    let mut sorted: Vec<&LaneCandidate> = candidates.iter().collect();
    sorted.sort_by(|a, b| {
        a.start_time
            .cmp(&b.start_time)
            .then_with(|| b.end_time.cmp(&a.end_time))
            .then_with(|| a.kind_rank.cmp(&b.kind_rank))
            .then_with(|| a.entity_id.cmp(&b.entity_id))
    });

    let mut results = Vec::with_capacity(sorted.len());
    let mut comp_start = 0usize;
    let mut comp_max_end = sorted[0].end_time;

    for i in 1..=sorted.len() {
        let flush = i == sorted.len() || sorted[i].start_time >= comp_max_end;
        if flush {
            let group = &sorted[comp_start..i];
            let mut lane_ends: Vec<NaiveTime> = Vec::new();
            let mut assigned: Vec<(usize, usize)> = Vec::with_capacity(group.len());

            for item in group {
                let reused_lane = lane_ends
                    .iter()
                    .position(|&lane_end| lane_end <= item.start_time);
                let lane_idx = match reused_lane {
                    Some(idx) => {
                        lane_ends[idx] = item.end_time;
                        idx
                    }
                    None => {
                        let idx = lane_ends.len();
                        lane_ends.push(item.end_time);
                        idx
                    }
                };
                assigned.push((item.index, lane_idx));
            }

            let total_lanes = lane_ends.len().max(1);
            for (orig_idx, lane_index) in assigned {
                results.push((
                    orig_idx,
                    LaneAssignment {
                        lane_index,
                        total_lanes,
                    },
                ));
            }

            if i < sorted.len() {
                comp_start = i;
                comp_max_end = sorted[i].end_time;
            }
        } else if sorted[i].end_time > comp_max_end {
            comp_max_end = sorted[i].end_time;
        }
    }

    results
}
