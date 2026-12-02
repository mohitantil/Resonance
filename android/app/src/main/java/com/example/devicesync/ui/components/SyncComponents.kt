package com.example.devicesync.ui.components

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.*
import androidx.compose.material.icons.automirrored.filled.HelpOutline
import androidx.compose.material.icons.automirrored.filled.Send
import androidx.compose.material.icons.automirrored.filled.OpenInNew
import androidx.compose.material3.*
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.example.devicesync.FormatUtils
import com.example.devicesync.data.ClipboardItem
import com.example.devicesync.data.TransferItem
import java.text.SimpleDateFormat
import java.util.*

// ─── Catppuccin Mocha palette ───────────────────────────────────────────

object SyncColors {
    val Base = Color(0xFF1E1E2E)
    val Surface0 = Color(0xFF313244)
    val Surface1 = Color(0xFF45475A)
    val Text = Color(0xFFCDD6F4)
    val Subtext = Color(0xFFA6ADC8)
    val Overlay = Color(0xFF6C7086)
    val Green = Color(0xFFA6E3A1)
    val Red = Color(0xFFF38BA8)
    val Blue = Color(0xFF89B4FA)
    val Mauve = Color(0xFFCBA6F7)
    val Yellow = Color(0xFFF9E2AF)
    val Peach = Color(0xFFFAB387)
}

// ─── Connection Status Card ─────────────────────────────────────────────

@Composable
fun ConnectionStatusCard(
    connectedClients: Int,
    connectedPeerLabel: String? = null,
    onDisconnect: (() -> Unit)? = null,
    modifier: Modifier = Modifier
) {
    val isConnected = connectedClients > 0

    Card(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(12.dp),
        colors = CardDefaults.cardColors(containerColor = SyncColors.Surface0)
    ) {
        Row(
            modifier = Modifier.padding(16.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Box(
                modifier = Modifier
                    .size(12.dp)
                    .clip(CircleShape)
                    .background(if (isConnected) SyncColors.Green else SyncColors.Red)
            )
            Spacer(modifier = Modifier.width(12.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = if (isConnected) "Connected ✓" else "Waiting for peer...",
                    color = SyncColors.Text,
                    fontWeight = FontWeight.SemiBold,
                    fontSize = 15.sp
                )
                Text(
                    text = if (isConnected) (connectedPeerLabel ?: "$connectedClients peer(s) connected via WebSocket")
                    else "Connect hotspot / same Wi-Fi, or Discover devices below",
                    color = SyncColors.Subtext,
                    fontSize = 12.sp,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
            if (isConnected && onDisconnect != null) {
                TextButton(onClick = onDisconnect) {
                    Text("Disconnect", color = SyncColors.Red, fontSize = 12.sp, fontWeight = FontWeight.SemiBold)
                }
            }
        }
    }
}

// ─── Mode Tab Selector ──────────────────────────────────────────────────

@Composable
fun ModeTabSelector(
    selectedIndex: Int,
    onTabSelected: (Int) -> Unit,
    modifier: Modifier = Modifier
) {
    PrimaryTabRow(
        selectedTabIndex = selectedIndex,
        containerColor = SyncColors.Surface0,
        contentColor = SyncColors.Mauve,
        modifier = modifier.clip(RoundedCornerShape(10.dp))
    ) {
        Tab(
            selected = selectedIndex == 0,
            onClick = { onTabSelected(0) },
            text = { Text("📋 Clipboard", fontWeight = FontWeight.SemiBold, fontSize = 13.sp) },
            selectedContentColor = SyncColors.Mauve,
            unselectedContentColor = SyncColors.Subtext
        )
        Tab(
            selected = selectedIndex == 1,
            onClick = { onTabSelected(1) },
            text = { Text("📁 Transfers", fontWeight = FontWeight.SemiBold, fontSize = 13.sp) },
            selectedContentColor = SyncColors.Mauve,
            unselectedContentColor = SyncColors.Subtext
        )
    }
}

// ─── File Transfer Actions Row ──────────────────────────────────────────

@Composable
fun FileTransferActionsRow(
    onPickPhotos: () -> Unit,
    onPickDocs: () -> Unit,
    modifier: Modifier = Modifier
) {
    Row(
        modifier = modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.spacedBy(10.dp)
    ) {
        Button(
            onClick = onPickPhotos,
            modifier = Modifier
                .weight(1f)
                .height(52.dp),
            shape = RoundedCornerShape(12.dp),
            colors = ButtonDefaults.buttonColors(containerColor = SyncColors.Blue)
        ) {
            Icon(
                imageVector = Icons.Default.PhotoLibrary,
                contentDescription = "Photos & Videos",
                tint = SyncColors.Base,
                modifier = Modifier.size(20.dp)
            )
            Spacer(modifier = Modifier.width(8.dp))
            Text(
                text = "Photos & Videos",
                color = SyncColors.Base,
                fontWeight = FontWeight.Bold,
                fontSize = 13.sp
            )
        }

        Button(
            onClick = onPickDocs,
            modifier = Modifier
                .weight(1f)
                .height(52.dp),
            shape = RoundedCornerShape(12.dp),
            colors = ButtonDefaults.buttonColors(containerColor = SyncColors.Mauve)
        ) {
            Icon(
                imageVector = Icons.Default.FolderOpen,
                contentDescription = "Documents",
                tint = SyncColors.Base,
                modifier = Modifier.size(20.dp)
            )
            Spacer(modifier = Modifier.width(8.dp))
            Text(
                text = "Documents",
                color = SyncColors.Base,
                fontWeight = FontWeight.Bold,
                fontSize = 13.sp
            )
        }
    }
}

// ─── Storage Settings Card ──────────────────────────────────────────────

@Composable
fun StorageSettingsCard(
    storagePathDescription: String,
    onChangeFolder: () -> Unit,
    onResetDefault: () -> Unit,
    modifier: Modifier = Modifier
) {
    val isCustom = storagePathDescription.startsWith("Custom:")

    Card(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(12.dp),
        colors = CardDefaults.cardColors(containerColor = SyncColors.Surface0)
    ) {
        Column(modifier = Modifier.padding(14.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Icon(
                    imageVector = Icons.Default.Save,
                    contentDescription = null,
                    tint = SyncColors.Peach,
                    modifier = Modifier.size(18.dp)
                )
                Spacer(modifier = Modifier.width(8.dp))
                Text(
                    text = "Storage Location",
                    color = SyncColors.Text,
                    fontWeight = FontWeight.SemiBold,
                    fontSize = 13.sp
                )
            }

            Spacer(modifier = Modifier.height(4.dp))

            Text(
                text = storagePathDescription,
                color = SyncColors.Overlay,
                fontSize = 12.sp,
                maxLines = 2,
                overflow = TextOverflow.Ellipsis
            )

            Spacer(modifier = Modifier.height(8.dp))

            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                OutlinedButton(
                    onClick = onChangeFolder,
                    shape = RoundedCornerShape(8.dp),
                    colors = ButtonDefaults.outlinedButtonColors(contentColor = SyncColors.Peach)
                ) {
                    Text("Change Folder", fontSize = 12.sp)
                }

                if (isCustom) {
                    TextButton(
                        onClick = onResetDefault,
                        colors = ButtonDefaults.textButtonColors(contentColor = SyncColors.Subtext)
                    ) {
                        Text("Reset to Default", fontSize = 12.sp)
                    }
                }
            }
        }
    }
}

// ─── File Transfer History Card ─────────────────────────────────────────

@Composable
fun TransferHistoryCard(
    item: TransferItem,
    activeProgress: com.example.devicesync.FileTransferManager.TransferProgress? = null,
    onOpen: (TransferItem) -> Unit,
    modifier: Modifier = Modifier
) {
    val timeFormat = remember { SimpleDateFormat("HH:mm:ss", Locale.getDefault()) }
    val isSent = item.direction == "sent"

    val iconText = when {
        item.mimeType.startsWith("image/") -> "🖼️"
        item.mimeType.startsWith("video/") -> "🎬"
        item.mimeType.startsWith("audio/") -> "🎵"
        item.mimeType.contains("pdf") -> "📕"
        item.mimeType.contains("zip") || item.mimeType.contains("rar") -> "📦"
        else -> "📄"
    }

    val (statusLabel, statusColor) = when (item.status) {
        "in_progress" -> {
            val pct = activeProgress?.percent ?: 0
            (if (isSent) "↑ Sending ($pct%)" else "↓ Receiving ($pct%)") to SyncColors.Yellow
        }
        "failed" -> (if (isSent) "✕ Send Failed" else "✕ Receive Failed") to SyncColors.Red
        else -> (if (isSent) "↑ Sent to PC ✓" else "↓ Received ✓") to (if (isSent) SyncColors.Blue else SyncColors.Green)
    }

    Card(
        modifier = modifier
            .fillMaxWidth()
            .clickable(enabled = item.status == "completed" && !item.localUriOrPath.isNullOrBlank()) { onOpen(item) },
        shape = RoundedCornerShape(10.dp),
        colors = CardDefaults.cardColors(containerColor = SyncColors.Surface1)
    ) {
        Column(modifier = Modifier.padding(12.dp)) {
            Row(
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(text = iconText, fontSize = 24.sp)
                Spacer(modifier = Modifier.width(12.dp))
                Column(modifier = Modifier.weight(1f)) {
                    Text(
                        text = item.fileName,
                        color = SyncColors.Text,
                        fontSize = 14.sp,
                        fontWeight = FontWeight.Medium,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                    Spacer(modifier = Modifier.height(2.dp))
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text(
                            text = statusLabel,
                            color = statusColor,
                            fontSize = 11.sp,
                            fontWeight = FontWeight.SemiBold
                        )
                        Spacer(modifier = Modifier.width(8.dp))
                        Text(
                            text = FormatUtils.formatBytes(item.fileSize),
                            color = SyncColors.Subtext,
                            fontSize = 11.sp
                        )
                        Spacer(modifier = Modifier.width(8.dp))
                        Text(
                            text = timeFormat.format(Date(item.timestamp)),
                            color = SyncColors.Overlay,
                            fontSize = 11.sp
                        )
                    }
                }

                if (item.status == "completed" && !item.localUriOrPath.isNullOrBlank()) {
                    Icon(
                        imageVector = Icons.AutoMirrored.Filled.OpenInNew,
                        contentDescription = "Open",
                        tint = SyncColors.Subtext,
                        modifier = Modifier.size(18.dp)
                    )
                }
            }

            if (item.status == "in_progress" && activeProgress != null) {
                Spacer(modifier = Modifier.height(8.dp))
                LinearProgressIndicator(
                    progress = { activeProgress.percent / 100f },
                    modifier = Modifier
                        .fillMaxWidth()
                        .height(4.dp)
                        .clip(RoundedCornerShape(2.dp)),
                    color = SyncColors.Mauve,
                    trackColor = SyncColors.Surface0
                )
            }
        }
    }
}

// ─── Send Clipboard Button ──────────────────────────────────────────────

@Composable
fun SendClipboardButton(
    onClick: () -> Unit,
    modifier: Modifier = Modifier
) {
    Button(
        onClick = onClick,
        modifier = modifier
            .fillMaxWidth()
            .height(52.dp),
        shape = RoundedCornerShape(12.dp),
        colors = ButtonDefaults.buttonColors(containerColor = SyncColors.Mauve)
    ) {
        Icon(
            imageVector = Icons.AutoMirrored.Filled.Send,
            contentDescription = "Send",
            tint = SyncColors.Base
        )
        Spacer(modifier = Modifier.width(10.dp))
        Text(
            text = "Send Clipboard to Peer",
            color = SyncColors.Base,
            fontWeight = FontWeight.Bold,
            fontSize = 15.sp
        )
    }
}

// ─── Paste & Send Text Field Card ───────────────────────────────────────

@Composable
fun PasteAndSendCard(
    pasteText: String,
    onTextChange: (String) -> Unit,
    onPasteFromClipboard: () -> Unit,
    onSend: () -> Unit,
    modifier: Modifier = Modifier
) {
    Card(
        modifier = modifier,
        shape = RoundedCornerShape(12.dp),
        colors = CardDefaults.cardColors(containerColor = SyncColors.Surface0)
    ) {
        Column(modifier = Modifier.padding(12.dp)) {
            Text(
                text = "Or paste / type text to send:",
                color = SyncColors.Subtext,
                fontSize = 12.sp,
                modifier = Modifier.padding(bottom = 8.dp)
            )

            OutlinedTextField(
                value = pasteText,
                onValueChange = onTextChange,
                modifier = Modifier.fillMaxWidth(),
                placeholder = { Text("Paste text here...", color = SyncColors.Overlay) },
                colors = OutlinedTextFieldDefaults.colors(
                    focusedTextColor = SyncColors.Text,
                    unfocusedTextColor = SyncColors.Text,
                    cursorColor = SyncColors.Mauve,
                    focusedBorderColor = SyncColors.Mauve,
                    unfocusedBorderColor = SyncColors.Surface1
                ),
                maxLines = 3,
                shape = RoundedCornerShape(8.dp)
            )

            Spacer(modifier = Modifier.height(8.dp))

            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                OutlinedButton(
                    onClick = onPasteFromClipboard,
                    modifier = Modifier.weight(1f),
                    shape = RoundedCornerShape(8.dp),
                    colors = ButtonDefaults.outlinedButtonColors(contentColor = SyncColors.Blue)
                ) {
                    Icon(
                        imageVector = Icons.Default.ContentPaste,
                        contentDescription = "Paste",
                        modifier = Modifier.size(18.dp)
                    )
                    Spacer(modifier = Modifier.width(6.dp))
                    Text("Paste", fontSize = 13.sp)
                }

                Button(
                    onClick = onSend,
                    modifier = Modifier.weight(1f),
                    shape = RoundedCornerShape(8.dp),
                    enabled = pasteText.isNotBlank(),
                    colors = ButtonDefaults.buttonColors(
                        containerColor = SyncColors.Green,
                        disabledContainerColor = SyncColors.Surface1
                    )
                ) {
                    Icon(
                        imageVector = Icons.AutoMirrored.Filled.Send,
                        contentDescription = "Send",
                        tint = SyncColors.Base,
                        modifier = Modifier.size(18.dp)
                    )
                    Spacer(modifier = Modifier.width(6.dp))
                    Text("Send", color = SyncColors.Base, fontSize = 13.sp)
                }
            }
        }
    }
}

// ─── Clipboard History Card ─────────────────────────────────────────────

@Composable
fun ClipboardHistoryCard(
    item: ClipboardItem,
    onCopy: ((String) -> Unit)? = null,
    modifier: Modifier = Modifier
) {
    val timeFormat = remember { SimpleDateFormat("HH:mm:ss", Locale.getDefault()) }
    val isAndroid = item.source == "android"

    Card(
        modifier = modifier
            .fillMaxWidth()
            .clickable(enabled = onCopy != null) { onCopy?.invoke(item.content) },
        shape = RoundedCornerShape(10.dp),
        colors = CardDefaults.cardColors(containerColor = SyncColors.Surface1)
    ) {
        Row(
            modifier = Modifier.padding(12.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = item.content,
                    color = SyncColors.Text,
                    fontSize = 14.sp,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis
                )
                Spacer(modifier = Modifier.height(4.dp))
                Row {
                    val sourceLabel = when (item.source) {
                        "android" -> "📱 Android"
                        "windows" -> "💻 Windows"
                        else -> "🔗 ${item.source}"
                    }
                    Text(
                        text = sourceLabel,
                        color = if (isAndroid) SyncColors.Blue else SyncColors.Mauve,
                        fontSize = 11.sp,
                        fontWeight = FontWeight.Medium
                    )
                    Spacer(modifier = Modifier.width(12.dp))
                    Text(
                        text = timeFormat.format(Date(item.timestamp)),
                        color = SyncColors.Overlay,
                        fontSize = 11.sp
                    )
                }
            }

            if (onCopy != null) {
                IconButton(onClick = { onCopy(item.content) }) {
                    Icon(
                        imageVector = Icons.Default.ContentCopy,
                        contentDescription = "Copy to clipboard",
                        tint = SyncColors.Mauve,
                        modifier = Modifier.size(20.dp)
                    )
                }
            }
        }
    }
}

// ─── Empty States ───────────────────────────────────────────────────────

@Composable
fun ClipboardEmptyState(modifier: Modifier = Modifier) {
    Box(
        modifier = modifier
            .fillMaxWidth()
            .padding(32.dp),
        contentAlignment = Alignment.Center
    ) {
        Text(
            text = "No clipboard items yet.\nCopy something and tap Send!",
            color = SyncColors.Overlay,
            fontSize = 14.sp
        )
    }
}

@Composable
fun TransferEmptyState(modifier: Modifier = Modifier) {
    Box(
        modifier = modifier
            .fillMaxWidth()
            .padding(32.dp),
        contentAlignment = Alignment.Center
    ) {
        Text(
            text = "No file transfers yet.\nTap 'Photos & Videos' or 'Documents' above,\nor share any file from your gallery/files app!",
            color = SyncColors.Overlay,
            fontSize = 14.sp
        )
    }
}

// ─── Status Toast ───────────────────────────────────────────────────────

@Composable
fun StatusMessage(
    message: String,
    modifier: Modifier = Modifier
) {
    if (message.isNotBlank()) {
        Text(
            text = message,
            color = SyncColors.Green,
            fontSize = 13.sp,
            modifier = modifier.padding(start = 4.dp)
        )
    }
}

@Composable
fun NotificationMirroringSettingsSection(
    ownFingerprint: String,
    permissionGranted: Boolean,
    listenerBound: Boolean,
    mirroringEnabled: Boolean,
    mirrorAllApps: Boolean,
    onToggleMirroring: (Boolean) -> Unit,
    onToggleMirrorAll: (Boolean) -> Unit,
    onOpenPermissionSettings: () -> Unit,
    onOpenAppInfo: () -> Unit,
    onOpenAppsPicker: () -> Unit,
    onSendTestNotification: () -> Unit
) {
    val (statusLabel, statusColor) = when {
        permissionGranted && listenerBound -> "Active ✓" to SyncColors.Green
        permissionGranted -> "Enabled (reconnecting listener)" to SyncColors.Yellow
        else -> "Permission Disabled" to SyncColors.Red
    }

    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        HorizontalDivider(color = SyncColors.Surface1)
        Text("Device Identity Fingerprint", color = SyncColors.Subtext, fontSize = 12.sp)
        Text(
            text = ownFingerprint,
            color = SyncColors.Yellow,
            fontWeight = FontWeight.SemiBold,
            fontSize = 13.sp
        )

        HorizontalDivider(color = SyncColors.Surface1)
        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween,
            modifier = Modifier.fillMaxWidth()
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text("Notification Mirroring", color = SyncColors.Text, fontWeight = FontWeight.SemiBold, fontSize = 13.sp)
                Text(statusLabel, color = statusColor, fontSize = 11.sp)
            }
            Switch(
                checked = mirroringEnabled,
                onCheckedChange = onToggleMirroring
            )
        }

        if (!permissionGranted) {
            Text(
                text = "On Android 13+, first open Notification Access, then return via App Info (3-dot menu -> Allow restricted settings).",
                color = SyncColors.Subtext,
                fontSize = 11.sp
            )
        }

        Row(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.fillMaxWidth()) {
            OutlinedButton(
                onClick = onOpenPermissionSettings,
                modifier = Modifier.weight(1f),
                contentPadding = PaddingValues(horizontal = 8.dp, vertical = 6.dp)
            ) {
                Text("Notification Access", fontSize = 11.sp, color = SyncColors.Blue, maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
            OutlinedButton(
                onClick = onOpenAppInfo,
                modifier = Modifier.weight(1f),
                contentPadding = PaddingValues(horizontal = 8.dp, vertical = 6.dp)
            ) {
                Text("App Info", fontSize = 11.sp, color = SyncColors.Peach, maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
        }

        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween,
            modifier = Modifier.fillMaxWidth()
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text("Mirror All Apps", color = SyncColors.Text, fontSize = 13.sp)
                Text("Off = Messages, Email & Calls only", color = SyncColors.Subtext, fontSize = 11.sp)
            }
            Switch(
                checked = mirrorAllApps,
                onCheckedChange = onToggleMirrorAll
            )
        }

        Row(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.fillMaxWidth()) {
            OutlinedButton(
                onClick = onOpenAppsPicker,
                modifier = Modifier.weight(1f),
                contentPadding = PaddingValues(horizontal = 8.dp, vertical = 6.dp)
            ) {
                Text("Mirrored Apps", fontSize = 11.sp, color = SyncColors.Mauve, maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
            /* Safely commented out for release UI; keep helper/wiring intact for future diagnostics:
            OutlinedButton(
                onClick = onSendTestNotification,
                modifier = Modifier.weight(1f),
                contentPadding = PaddingValues(horizontal = 8.dp, vertical = 6.dp)
            ) {
                Text("Send Test Alert", fontSize = 11.sp, color = SyncColors.Green, maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
            */
        }
    }
}

@Composable
fun HelpGuideDialog(onDismiss: () -> Unit) {
    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = SyncColors.Base,
        title = {
            Column {
                Text(
                    text = "❓ DeviceSync User Guide",
                    color = SyncColors.Text,
                    fontWeight = FontWeight.Bold,
                    fontSize = 16.sp
                )
                Text(
                    text = "What DeviceSync can do and how to send files quickly.",
                    color = SyncColors.Subtext,
                    fontSize = 11.sp
                )
            }
        },
        text = {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .heightIn(max = 430.dp)
                    .verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                HelpGuideSection(
                    title = "⚡ Quick Share & Right-Click Send",
                    accentColor = SyncColors.Mauve,
                    lines = listOf(
                        "1. On Android, tap Share in any app (Gallery, Files, or Browser).",
                        "2. Choose Send to PC (DeviceSync) to queue one or multiple files right away.",
                        "3. On Windows, click '⚡ Add to Right-Click Menu' once, then right-click any file or folder → Send to → Send via DeviceSync.",
                        "4. You can also tap Photos & Videos or Documents here, or drag and drop files onto the Windows app."
                    )
                )
                HelpGuideSection(
                    title = "📶 File Size Limits by Network",
                    accentColor = SyncColors.Green,
                    lines = listOf(
                        "• Direct Mobile Hotspot (Up to 15 GB per file): Connect via phone hotspot for top speed on large videos and archives.",
                        "• Shared Wi-Fi Network (Up to 5 GB per file): Great for daily files on the same Wi-Fi, with a hotspot suggestion above 500 MB."
                    )
                )
                HelpGuideSection(
                    title = "🔗 Connecting Devices",
                    accentColor = SyncColors.Blue,
                    lines = listOf(
                        "• Connects your Android phone and Windows PC directly over hotspot or shared Wi-Fi without cloud storage or internet.",
                        "• Discovers nearby devices automatically and reconnects smoothly with peers you have already approved."
                    )
                )
                HelpGuideSection(
                    title = "📁 File Transfers & Storage",
                    accentColor = SyncColors.Peach,
                    lines = listOf(
                        "• Sends and receives photos, videos, documents, and folders in both directions with live progress.",
                        "• Lets you open received files directly from Transfer Activity and customize your save folder anytime."
                    )
                )
                HelpGuideSection(
                    title = "📋 Clipboard Sync",
                    accentColor = SyncColors.Yellow,
                    lines = listOf(
                        "• Syncs copied text and links seamlessly between your phone and PC whenever both devices are connected.",
                        "• Keeps recent copied snippets in history so you can copy an older entry again with a single tap."
                    )
                )
                HelpGuideSection(
                    title = "🔔 Notification Mirroring (Phone → PC)",
                    accentColor = SyncColors.Mauve,
                    lines = listOf(
                        "• Shows new phone notifications on your Windows desktop as clean, read-only system pop-ups.",
                        "• Lets you pause mirroring anytime, pick which apps mirror alerts, and copy alert text on your PC."
                    )
                )
                HelpGuideSection(
                    title = "🛡️ Controls & Privacy",
                    accentColor = SyncColors.Green,
                    lines = listOf(
                        "• Lets you review and revoke remembered devices or customize device names anytime in Settings.",
                        "• Automatically clears mirrored session alerts from your PC when the desktop app closes."
                    )
                )
            }
        },
        confirmButton = {
            TextButton(onClick = onDismiss) {
                Text("Got It", color = SyncColors.Mauve, fontWeight = FontWeight.SemiBold)
            }
        }
    )
}

@Composable
private fun HelpGuideSection(
    title: String,
    accentColor: Color,
    lines: List<String>
) {
    Card(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(10.dp),
        colors = CardDefaults.cardColors(containerColor = SyncColors.Surface0)
    ) {
        Column(
            modifier = Modifier.padding(12.dp),
            verticalArrangement = Arrangement.spacedBy(4.dp)
        ) {
            Text(
                text = title,
                color = accentColor,
                fontSize = 12.sp,
                fontWeight = FontWeight.Bold
            )
            lines.forEach { line ->
                Text(
                    text = line,
                    color = SyncColors.Text,
                    fontSize = 11.sp,
                    lineHeight = 16.sp
                )
            }
        }
    }
}
