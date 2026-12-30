package com.scheduler.app.ui.components

import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.graphics.vector.path
import androidx.compose.ui.unit.dp

/** Crisp custom Material-style vector icons without adding material-icons-extended dependency. */
object ScheduleIcons {
    val Filter: ImageVector by lazy {
        vectorIcon("Filter") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 2f, strokeLineCap = StrokeCap.Round) {
                moveTo(3f, 6f)
                lineTo(21f, 6f)
                moveTo(6f, 12f)
                lineTo(18f, 12f)
                moveTo(10f, 18f)
                lineTo(14f, 18f)
            }
        }
    }

    val Adjustments: ImageVector by lazy {
        vectorIcon("Adjustments") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 2f,
                strokeLineCap = StrokeCap.Round, strokeLineJoin = StrokeJoin.Round) {
                moveTo(3f, 7f)
                lineTo(20f, 7f)
                lineTo(16f, 3f)
                moveTo(21f, 17f)
                lineTo(4f, 17f)
                lineTo(8f, 21f)
            }
        }
    }

    val Search: ImageVector by lazy {
        vectorIcon("Search") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 2f, strokeLineCap = StrokeCap.Round) {
                moveTo(10f, 3f)
                arcTo(7f, 7f, 0f, true, true, 10f, 17f)
                arcTo(7f, 7f, 0f, true, true, 10f, 3f)
                moveTo(15f, 15f)
                lineTo(21f, 21f)
            }
        }
    }

    val Time: ImageVector by lazy {
        vectorIcon("Time") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 1.8f, strokeLineCap = StrokeCap.Round) {
                moveTo(12f, 3f)
                arcTo(9f, 9f, 0f, true, true, 12f, 21f)
                arcTo(9f, 9f, 0f, true, true, 12f, 3f)
                moveTo(12f, 7f)
                lineTo(12f, 12f)
                lineTo(16f, 14f)
            }
        }
    }

    val Day: ImageVector by lazy {
        vectorIcon("Day") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 1.8f, strokeLineJoin = StrokeJoin.Round) {
                moveTo(5f, 4f); lineTo(19f, 4f); lineTo(19f, 20f); lineTo(5f, 20f); close()
                moveTo(5f, 9f); lineTo(19f, 9f)
                moveTo(9f, 14f); lineTo(15f, 14f)
            }
        }
    }

    val Week: ImageVector by lazy {
        vectorIcon("Week") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 1.8f, strokeLineJoin = StrokeJoin.Round) {
                moveTo(3f, 5f); lineTo(21f, 5f); lineTo(21f, 19f); lineTo(3f, 19f); close()
                moveTo(9f, 5f); lineTo(9f, 19f)
                moveTo(15f, 5f); lineTo(15f, 19f)
            }
        }
    }

    val Month: ImageVector by lazy {
        vectorIcon("Month") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 1.8f, strokeLineJoin = StrokeJoin.Round) {
                moveTo(4f, 5f); lineTo(20f, 5f); lineTo(20f, 20f); lineTo(4f, 20f); close()
                moveTo(4f, 10f); lineTo(20f, 10f)
                moveTo(8f, 3f); lineTo(8f, 7f)
                moveTo(16f, 3f); lineTo(16f, 7f)
                moveTo(9f, 14.5f); lineTo(10.5f, 14.5f)
                moveTo(13.5f, 14.5f); lineTo(15f, 14.5f)
            }
        }
    }

    val Agenda: ImageVector by lazy {
        vectorIcon("Agenda") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 1.9f, strokeLineCap = StrokeCap.Round) {
                moveTo(8f, 6f); lineTo(20f, 6f)
                moveTo(8f, 12f); lineTo(20f, 12f)
                moveTo(8f, 18f); lineTo(20f, 18f)
                moveTo(4f, 6f); lineTo(4.2f, 6f)
                moveTo(4f, 12f); lineTo(4.2f, 12f)
                moveTo(4f, 18f); lineTo(4.2f, 18f)
            }
        }
    }

    val Add: ImageVector by lazy {
        vectorIcon("Add") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 2.2f, strokeLineCap = StrokeCap.Round) {
                moveTo(12f, 5f); lineTo(12f, 19f)
                moveTo(5f, 12f); lineTo(19f, 12f)
            }
        }
    }

    val Close: ImageVector by lazy {
        vectorIcon("Close") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 2.1f, strokeLineCap = StrokeCap.Round) {
                moveTo(6f, 6f); lineTo(18f, 18f)
                moveTo(18f, 6f); lineTo(6f, 18f)
            }
        }
    }

    val Sync: ImageVector by lazy {
        vectorIcon("Sync") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 1.9f, strokeLineCap = StrokeCap.Round, strokeLineJoin = StrokeJoin.Round) {
                moveTo(20f, 12f); arcTo(8f, 8f, 0f, false, true, 6.3f, 17.6f)
                moveTo(4f, 12f); arcTo(8f, 8f, 0f, false, true, 17.7f, 6.4f)
                moveTo(18f, 3f); lineTo(18f, 7f); lineTo(14f, 7f)
                moveTo(6f, 21f); lineTo(6f, 17f); lineTo(10f, 17f)
            }
        }
    }

    val Settings: ImageVector by lazy {
        vectorIcon("Settings") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 1.8f, strokeLineCap = StrokeCap.Round) {
                moveTo(4f, 7f); lineTo(20f, 7f)
                moveTo(4f, 12f); lineTo(20f, 12f)
                moveTo(4f, 17f); lineTo(20f, 17f)
            }
            path(fill = SolidColor(Color.Black)) {
                moveTo(9f, 5.2f); arcTo(1.8f, 1.8f, 0f, true, true, 9f, 8.8f); arcTo(1.8f, 1.8f, 0f, true, true, 9f, 5.2f)
                moveTo(15f, 10.2f); arcTo(1.8f, 1.8f, 0f, true, true, 15f, 13.8f); arcTo(1.8f, 1.8f, 0f, true, true, 15f, 10.2f)
                moveTo(11f, 15.2f); arcTo(1.8f, 1.8f, 0f, true, true, 11f, 18.8f); arcTo(1.8f, 1.8f, 0f, true, true, 11f, 15.2f)
            }
        }
    }

    val ChevronLeft: ImageVector by lazy {
        vectorIcon("ChevronLeft") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 2.0f, strokeLineCap = StrokeCap.Round, strokeLineJoin = StrokeJoin.Round) {
                moveTo(15f, 6f); lineTo(9f, 12f); lineTo(15f, 18f)
            }
        }
    }

    val ChevronRight: ImageVector by lazy {
        vectorIcon("ChevronRight") {
            path(stroke = SolidColor(Color.Black), strokeLineWidth = 2.0f, strokeLineCap = StrokeCap.Round, strokeLineJoin = StrokeJoin.Round) {
                moveTo(9f, 6f); lineTo(15f, 12f); lineTo(9f, 18f)
            }
        }
    }

    private fun vectorIcon(name: String, block: ImageVector.Builder.() -> Unit): ImageVector =
        ImageVector.Builder(
            name = name,
            defaultWidth = 24.dp,
            defaultHeight = 24.dp,
            viewportWidth = 24f,
            viewportHeight = 24f,
        ).apply(block).build()
}
