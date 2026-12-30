package com.scheduler.app.ui.views

import com.scheduler.app.ffi.FfiTimelineItem

internal data class TimelinePlacement(
    val item: FfiTimelineItem,
    val top: Float,
    val height: Float,
    val lane: Int,
    val lanes: Int,
)

/** The native lanes cover timed events. The screen must also reserve space for ghosts and touchable short cards. */
internal fun layoutTimeline(
    items: List<FfiTimelineItem>,
    firstHour: Int,
    lastHour: Int,
    hourHeight: Float,
    minHeight: Float,
): List<TimelinePlacement> {
    if (items.isEmpty()) return emptyList()
    val bottom = (lastHour - firstHour) * hourHeight
    val minimum = minHeight.coerceAtMost(bottom)
    val positions = items.map {
        val start = (it.startMinutes.toInt() - firstHour * 60) * hourHeight / 60
        val end = (it.endMinutes.toInt() - firstHour * 60) * hourHeight / 60
        val top = start.coerceIn(0f, bottom - minimum)
        val height = (end - top - 2f).coerceAtLeast(minimum).coerceAtMost(bottom - top)
        TimelinePlacement(it, top, height, it.laneIndex.toInt(), it.totalLanes.toInt().coerceAtLeast(1))
    }
    // Always check the whole column. Even long cards may carry stale or identical lane indices.
    // Use the native ordering to break ties, without writing layout back into the snapshot.
    val sorted = positions.sortedWith(compareBy({ it.top }, { -it.height }, { it.lane }))
    val result = ArrayList<TimelinePlacement>(sorted.size)
    val ends = mutableListOf<Float>()
    var groupStart = 0
    var groupBottom = 0f
    fun finishGroup() {
        for (index in groupStart until result.size) {
            result[index] = result[index].copy(lanes = ends.size)
        }
        ends.clear()
        groupStart = result.size
    }
    for (card in sorted) {
        if (card.top >= groupBottom) finishGroup()
        val end = card.top + card.height
        var lane = ends.indexOfFirst { it <= card.top }
        if (lane == -1) {
            lane = ends.size
            ends.add(end)
        } else ends[lane] = end
        groupBottom = maxOf(groupBottom, end)
        result.add(card.copy(lane = lane))
    }
    finishGroup()
    return result
}

internal data class TimelineColumns(val widths: List<Int>, val offset: Int)

/**
 * Fit whole days around the chosen date. Work in pixels so the date strip and
 * grid agree even when the viewport width is not a multiple of the day count.
 */
internal fun timelineColumns(
    lanes: List<Int>, selected: Int, viewport: Int, minLane: Int, normalDay: Int,
): TimelineColumns {
    require(selected in lanes.indices && lanes.all { it > 0 })
    val minimum = lanes.map { it * minLane }
    val limit = (viewport / normalDay.coerceAtLeast(1)).coerceIn(1, lanes.size)
    var start = selected
    var end = selected
    var spare = (viewport - minimum[selected]).coerceAtLeast(0)
    // The selected column can be wider than the screen. In that case open at its first lane.
    for (count in limit downTo 2) {
        val first = maxOf(0, selected - count + 1)
        val last = minOf(selected, lanes.size - count)
        val candidate = (first..last)
            .filter { left -> minimum.subList(left, left + count).sum() <= viewport }
            .minByOrNull { left -> kotlin.math.abs(2 * (selected - left) - count + 1) } ?: continue
        start = candidate
        end = start + count - 1
        spare = viewport - minimum.subList(start, end + 1).sum()
        break
    }
    val count = end - start + 1
    val widths = minimum.mapIndexed { index, base ->
        if (index in start..end) base + spare / count + (if (index - start < spare % count) 1 else 0)
        else maxOf(base, normalDay)
    }
    return TimelineColumns(widths, widths.take(start).sum())
}
