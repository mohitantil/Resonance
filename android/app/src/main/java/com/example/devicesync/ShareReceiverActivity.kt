package com.example.devicesync

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.viewModels
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.example.devicesync.ui.components.SyncColors
import com.example.devicesync.ui.theme.DeviceSyncTheme
import com.example.devicesync.ui.viewmodel.ShareReceiverViewModel
import com.example.devicesync.ui.viewmodel.ShareResult
import com.example.devicesync.ui.viewmodel.ShareUiState
import kotlinx.coroutines.delay

/**
 * Handles incoming share intents from other apps (e.g. Gallery, Photos, Files).
 * Supports single file (ACTION_SEND) and batch files (ACTION_SEND_MULTIPLE).
 */
class ShareReceiverActivity : ComponentActivity() {

    private val viewModel: ShareReceiverViewModel by viewModels()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        viewModel.processIntentIfNeeded(intent)

        setContent {
            DeviceSyncTheme {
                when (val state = viewModel.uiState) {
                    is ShareUiState.Loading -> {
                        Box(
                            modifier = Modifier
                                .fillMaxSize()
                                .background(SyncColors.Base),
                            contentAlignment = Alignment.Center
                        ) {
                            CircularProgressIndicator(color = SyncColors.Mauve)
                        }
                    }

                    is ShareUiState.AwaitingHotspotConfirmation -> {
                        val formattedSize = FormatUtils.formatBytes(state.totalBytes)
                        Box(
                            modifier = Modifier
                                .fillMaxSize()
                                .background(SyncColors.Base)
                        ) {
                            AlertDialog(
                                onDismissRequest = viewModel::declineWifiLargeWarning,
                                containerColor = SyncColors.Surface0,
                                title = {
                                    Text(
                                        "Large Transfer Over Shared Wi-Fi",
                                        color = SyncColors.Text,
                                        fontWeight = FontWeight.Bold
                                    )
                                },
                                text = {
                                    Text(
                                        "You are sending $formattedSize over a shared Wi-Fi LAN, which requires strict chunked AES-256-GCM encryption.\n\nFor maximum speed and zero router bottlenecks, switch to Phone Hotspot Mode.",
                                        color = SyncColors.Subtext,
                                        fontSize = 13.sp
                                    )
                                },
                                confirmButton = {
                                    TextButton(onClick = viewModel::confirmSendOverWifiAnyway) {
                                        Text("Send Encrypted Anyway", color = SyncColors.Mauve)
                                    }
                                },
                                dismissButton = {
                                    TextButton(onClick = viewModel::declineWifiLargeWarning) {
                                        Text("Cancel & Use Hotspot", color = SyncColors.Green)
                                    }
                                }
                            )
                        }
                    }

                    is ShareUiState.Completed -> {
                        ShareReceiverScreen(
                            result = state.result,
                            onDismiss = { finish() }
                        )
                    }

                    is ShareUiState.Cancelled -> {
                        LaunchedEffect(Unit) {
                            finish()
                        }
                    }
                }
            }
        }
    }
}

@Composable
fun ShareReceiverScreen(
    result: ShareResult,
    onDismiss: () -> Unit
) {
    // Auto-dismiss after 2.5 seconds on success only
    LaunchedEffect(result) {
        if (result.shouldAutoDismiss) {
            delay(2500)
            onDismiss()
        }
    }

    Surface(
        modifier = Modifier.fillMaxSize(),
        color = SyncColors.Base
    ) {
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(24.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.Center
        ) {
            Box(
                modifier = Modifier
                    .size(80.dp)
                    .clip(RoundedCornerShape(20.dp))
                    .background(SyncColors.Surface0),
                contentAlignment = Alignment.Center
            ) {
                Text(
                    text = if (result.isSuccess) "⚡" else "⚠️",
                    fontSize = 36.sp
                )
            }

            Spacer(modifier = Modifier.height(20.dp))

            Text(
                text = result.title,
                style = MaterialTheme.typography.titleLarge,
                fontWeight = FontWeight.Bold,
                color = if (result.isSuccess) SyncColors.Green else SyncColors.Red
            )

            Spacer(modifier = Modifier.height(8.dp))

            Text(
                text = result.detail,
                style = MaterialTheme.typography.bodyMedium,
                color = SyncColors.Text,
                modifier = Modifier.padding(horizontal = 16.dp)
            )

            Spacer(modifier = Modifier.height(16.dp))

            Text(
                text = if (result.isSuccess) "Connected PC will automatically download this file" else "Please try again",
                style = MaterialTheme.typography.bodySmall,
                color = SyncColors.Overlay
            )

            Spacer(modifier = Modifier.height(28.dp))

            Button(
                onClick = onDismiss,
                colors = ButtonDefaults.buttonColors(containerColor = SyncColors.Surface1),
                shape = RoundedCornerShape(10.dp)
            ) {
                Text("Done", color = SyncColors.Text)
            }
        }
    }
}
