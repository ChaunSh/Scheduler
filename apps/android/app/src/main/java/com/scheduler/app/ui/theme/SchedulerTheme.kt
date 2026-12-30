package com.scheduler.app.ui.theme

import android.os.Build
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialExpressiveTheme
import androidx.compose.material3.MotionScheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.dynamicDarkColorScheme
import androidx.compose.material3.dynamicLightColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp

object SemanticColors {
    val CourseDefault = Color(0xFF3365B9)

    fun parseHex(hex: String?, fallback: Color = CourseDefault): Color {
        if (hex.isNullOrBlank()) return fallback
        return try {
            val clean = hex.trim().removePrefix("#")
            val parsed = clean.toLong(16)
            when (clean.length) {
                6 -> Color(0xFF000000L or parsed)
                8 -> Color(parsed)
                else -> fallback
            }
        } catch (_: NumberFormatException) {
            fallback
        }
    }
}

private val ExpressiveShapes = Shapes(
    small = RoundedCornerShape(8.dp),
    medium = RoundedCornerShape(12.dp),
    large = RoundedCornerShape(16.dp),
    extraLarge = RoundedCornerShape(20.dp),
)

// Keep schedules neutral. Selection, primary actions and small calendar markers carry the accent.
private val LightColors = lightColorScheme(
    primary = Color(0xFF235BB7), onPrimary = Color.White,
    primaryContainer = Color(0xFFE9F0FF), onPrimaryContainer = Color(0xFF184A9A),
    secondary = Color(0xFF50617A), onSecondary = Color.White,
    secondaryContainer = Color(0xFFEAF0FB), onSecondaryContainer = Color(0xFF234D8F),
    tertiary = Color(0xFF51637C), onTertiary = Color.White,
    tertiaryContainer = Color(0xFFEFF2F6), onTertiaryContainer = Color(0xFF33445C),
    background = Color(0xFFF7F8FA), onBackground = Color(0xFF182333),
    surface = Color.White, onSurface = Color(0xFF182333),
    surfaceVariant = Color(0xFFF2F4F8), onSurfaceVariant = Color(0xFF59677B),
    surfaceContainerLowest = Color.White,
    surfaceContainerLow = Color(0xFFF8F9FC), surfaceContainer = Color(0xFFF3F5F8),
    surfaceContainerHigh = Color(0xFFEEF1F6), surfaceContainerHighest = Color(0xFFE7EBF2),
    outline = Color(0xFF7C899C), outlineVariant = Color(0xFFE1E6EE),
    error = Color(0xFFB02E34), onError = Color.White,
    errorContainer = Color(0xFFFDEEEE), onErrorContainer = Color(0xFF8E252A),
)

private val DarkColors = darkColorScheme(
    primary = Color(0xFFA2C4FF), onPrimary = Color(0xFF0D2D5A),
    primaryContainer = Color(0xFF243B5D), onPrimaryContainer = Color(0xFFCBDEFF),
    secondary = Color(0xFFB6C3D8), onSecondary = Color(0xFF162538),
    secondaryContainer = Color(0xFF25374F), onSecondaryContainer = Color(0xFFCBDEFF),
    tertiary = Color(0xFFB7C6DC), onTertiary = Color(0xFF162538),
    tertiaryContainer = Color(0xFF283341), onTertiaryContainer = Color(0xFFD6E2F4),
    background = Color(0xFF11161F), onBackground = Color(0xFFE8EDF5),
    surface = Color(0xFF151A23), onSurface = Color(0xFFE8EDF5),
    surfaceVariant = Color(0xFF222A36), onSurfaceVariant = Color(0xFFABB7C9),
    surfaceContainerLowest = Color(0xFF11161F),
    surfaceContainerLow = Color(0xFF1A202B), surfaceContainer = Color(0xFF202734),
    surfaceContainerHigh = Color(0xFF252D3B), surfaceContainerHighest = Color(0xFF303A49),
    outline = Color(0xFF8592A6), outlineVariant = Color(0xFF303B4D),
    error = Color(0xFFFFB4AE), onError = Color(0xFF61161B),
    errorContainer = Color(0xFF48272D), onErrorContainer = Color(0xFFFFC9C4),
)

@Composable
fun SchedulerTheme(
    darkTheme: Boolean = isSystemInDarkTheme(),
    dynamicColor: Boolean = false,
    content: @Composable () -> Unit,
) {
    val colorScheme = when {
        dynamicColor && Build.VERSION.SDK_INT >= Build.VERSION_CODES.S -> {
            val ctx = LocalContext.current
            if (darkTheme) dynamicDarkColorScheme(ctx) else dynamicLightColorScheme(ctx)
        }
        darkTheme -> DarkColors
        else -> LightColors
    }

    MaterialExpressiveTheme(
        motionScheme = MotionScheme.expressive(),
        colorScheme = colorScheme,
        shapes = ExpressiveShapes,
        content = content,
    )
}
