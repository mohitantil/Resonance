package com.example.devicesync.ui.theme

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import com.example.devicesync.ui.components.SyncColors

private val CatppuccinMochaScheme = darkColorScheme(
    primary = SyncColors.Mauve,
    onPrimary = SyncColors.Base,
    secondary = SyncColors.Blue,
    onSecondary = SyncColors.Base,
    tertiary = SyncColors.Green,
    onTertiary = SyncColors.Base,
    background = SyncColors.Base,
    onBackground = SyncColors.Text,
    surface = SyncColors.Surface0,
    onSurface = SyncColors.Text,
    surfaceVariant = SyncColors.Surface1,
    onSurfaceVariant = SyncColors.Subtext,
    outline = SyncColors.Surface1,
    error = SyncColors.Red,
    onError = SyncColors.Base
)

@Composable
fun DeviceSyncTheme(
    content: @Composable () -> Unit
) {
    MaterialTheme(
        colorScheme = CatppuccinMochaScheme,
        typography = Typography,
        content = content
    )
}
