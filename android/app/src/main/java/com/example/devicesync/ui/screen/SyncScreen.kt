package com.example.devicesync.ui.screen

import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.util.Log
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Image
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.HelpOutline
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.*
import androidx.compose.runtime.*
import kotlinx.coroutines.launch
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.example.devicesync.FileTransferManager
import com.example.devicesync.R
import com.example.devicesync.data.TransferItem
import com.example.devicesync.ui.components.*
import com.example.devicesync.ui.viewmodel.SyncViewModel

/**
 * Main sync screen — assembles UI components and wires them to the ViewModel.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SyncScreen(viewModel: SyncViewModel) {
    val context = LocalContext.current
    val clipboardManager = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
    val clipboardItems by viewModel.clipboardItems.collectAsState()
    val transferItems by viewModel.transferItems.collectAsState()
    val connectionRequest by viewModel.pendingConnectionRequest.collectAsState()
    val trustedDevices by viewModel.trustedDevices.collectAsState()
    val connectedPeerLabel by viewModel.connectedPeerLabel.collectAsState()
    val activeProgressMap by FileTransferManager.progressFlow.collectAsState()
    var showTrustedDevices by remember { mutableStateOf(false) }
    var showSettings by remember { mutableStateOf(false) }
    var showMirroredApps by remember { mutableStateOf(false) }
    var showAvailableDevices by remember { mutableStateOf(false) }
    var showHelpGuide by remember { mutableStateOf(false) }
    val snackbarHostState = remember { SnackbarHostState() }
    val coroutineScope = rememberCoroutineScope()
    val lifecycleOwner = LocalLifecycleOwner.current

    LaunchedEffect(Unit) {
        FileTransferManager.failureEvents.collect { errorMsg ->
            snackbarHostState.showSnackbar(
                message = errorMsg,
                actionLabel = "ERROR",
                duration = SnackbarDuration.Short
            )
        }
    }

    DisposableEffect(lifecycleOwner) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) {
                viewModel.refreshNotificationStatus()
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
    }

    // ── Modern Pickers ──
    val photoPickerLauncher = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.PickMultipleVisualMedia(),
        onResult = { uris -> if (uris.isNotEmpty()) viewModel.sendFiles(uris) }
    )
    val docPickerLauncher = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.OpenMultipleDocuments(),
        onResult = { uris -> if (uris.isNotEmpty()) viewModel.sendFiles(uris) }
    )
    val folderPickerLauncher = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.OpenDocumentTree(),
        onResult = { treeUri -> if (treeUri != null) viewModel.updateCustomStorageUri(treeUri) }
    )

    Scaffold(
        containerColor = SyncColors.Base,
        snackbarHost = {
            SnackbarHost(hostState = snackbarHostState) { data ->
                val isError = data.visuals.actionLabel == "ERROR"
                Snackbar(
                    containerColor = SyncColors.Surface1,
                    contentColor = if (isError) SyncColors.Red else SyncColors.Green,
                    shape = RoundedCornerShape(10.dp),
                    modifier = Modifier.padding(12.dp)
                ) {
                    Text(data.visuals.message, fontSize = 13.sp, fontWeight = FontWeight.Medium)
                }
            }
        },
        topBar = {
            CenterAlignedTopAppBar(
                title = {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Image(
                            painter = painterResource(id = R.drawable.app_logo),
                            contentDescription = "Logo",
                            modifier = Modifier.size(28.dp).clip(RoundedCornerShape(6.dp))
                        )
                        Spacer(modifier = Modifier.width(8.dp))
                        Text(
                            text = "DeviceSync",
                            color = SyncColors.Text,
                            fontWeight = FontWeight.Bold,
                            fontSize = 19.sp
                        )
                    }
                },
                actions = {
                    IconButton(onClick = { showSettings = true }) {
                        Icon(
                            imageVector = Icons.Default.Settings,
                            contentDescription = "Settings",
                            tint = SyncColors.Subtext
                        )
                    }
                },
                colors = TopAppBarDefaults.topAppBarColors(containerColor = SyncColors.Base)
            )
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .padding(horizontal = 16.dp)
        ) {
            // ── Connection status card ──
            ConnectionStatusCard(
                connectedClients = viewModel.connectedClientsCount,
                connectedPeerLabel = connectedPeerLabel,
                onDisconnect = { viewModel.disconnectPeer() }
            )

            Spacer(modifier = Modifier.height(10.dp))

            // ── Mode Tab Selector ──
            ModeTabSelector(
                selectedIndex = viewModel.selectedTabIndex,
                onTabSelected = viewModel::setTabIndex
            )

            // ── Transient status message ──
            StatusMessage(
                message = viewModel.sendStatus,
                modifier = Modifier.padding(vertical = 4.dp)
            )

            Spacer(modifier = Modifier.height(6.dp))

            connectionRequest?.let { request ->
                AlertDialog(
                    onDismissRequest = { request.onResult(false) },
                    containerColor = SyncColors.Surface0,
                    title = {
                        Text(
                            "New Device Connection",
                            color = SyncColors.Text,
                            fontWeight = FontWeight.Bold,
                            fontSize = 16.sp
                        )
                    },
                    text = {
                        Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            Text(
                                "Allow connection from ${request.deviceName} (${request.platform.replaceFirstChar { it.uppercase() }})?",
                                color = SyncColors.Subtext,
                                fontSize = 13.sp
                            )
                            if (request.fingerprint.isNotBlank()) {
                                Text(
                                    "Peer Fingerprint: ${request.fingerprint}",
                                    color = SyncColors.Yellow,
                                    fontWeight = FontWeight.SemiBold,
                                    fontSize = 12.sp
                                )
                                Text(
                                    "Your Fingerprint: ${viewModel.ownIdentityFingerprint}",
                                    color = SyncColors.Blue,
                                    fontSize = 12.sp
                                )
                            }
                        }
                    },
                    confirmButton = {
                        TextButton(onClick = { request.onResult(true) }) {
                            Text("Approve", color = SyncColors.Green, fontWeight = FontWeight.SemiBold)
                        }
                    },
                    dismissButton = {
                        TextButton(onClick = { request.onResult(false) }) {
                            Text("Decline", color = SyncColors.Red)
                        }
                    }
                )
            }

            viewModel.pendingWifiLargeWarning?.let { warning ->
                val formattedSize = com.example.devicesync.FormatUtils.formatBytes(warning.totalBytes)
                AlertDialog(
                    onDismissRequest = viewModel::dismissWifiLargeWarning,
                    containerColor = SyncColors.Surface0,
                    title = { Text("Large Transfer Over Shared Wi-Fi", color = SyncColors.Text, fontWeight = FontWeight.Bold) },
                    text = {
                        Text(
                            "You are sending $formattedSize over a shared Wi-Fi LAN, which requires strict chunked AES-256-GCM encryption.\n\nFor maximum speed, switch to Phone Hotspot Mode.",
                            color = SyncColors.Subtext, fontSize = 13.sp
                        )
                    },
                    confirmButton = {
                        TextButton(onClick = viewModel::confirmSendOverWifiAnyway) {
                            Text("Send Encrypted Anyway", color = SyncColors.Mauve)
                        }
                    },
                    dismissButton = {
                        TextButton(onClick = viewModel::dismissWifiLargeWarning) {
                            Text("Cancel & Use Hotspot", color = SyncColors.Green)
                        }
                    }
                )
            }

            if (viewModel.selectedTabIndex == 0) {
                // ══ CLIPBOARD SYNC VIEW ══
                SendClipboardButton(onClick = { viewModel.readAndSendClipboard(clipboardManager) })

                Spacer(modifier = Modifier.height(6.dp))

                // ── Available & Trusted Devices row ──
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    OutlinedButton(
                        onClick = {
                            viewModel.clearConnectError()
                            showAvailableDevices = true
                            viewModel.scanForDevices()
                        },
                        modifier = Modifier.weight(1f),
                        shape = RoundedCornerShape(10.dp),
                        colors = ButtonDefaults.outlinedButtonColors(contentColor = SyncColors.Green)
                    ) {
                        Text(
                            text = "📡 Discover",
                            fontSize = 12.sp,
                            fontWeight = FontWeight.Medium,
                            maxLines = 1
                        )
                    }

                    OutlinedButton(
                        onClick = { showTrustedDevices = true },
                        modifier = Modifier.weight(1f),
                        shape = RoundedCornerShape(10.dp),
                        colors = ButtonDefaults.outlinedButtonColors(contentColor = SyncColors.Mauve)
                    ) {
                        Text(
                            text = "🔐 Trusted (${trustedDevices.size})",
                            fontSize = 12.sp,
                            fontWeight = FontWeight.Medium,
                            maxLines = 1
                        )
                    }
                }

                Spacer(modifier = Modifier.height(10.dp))

                PasteAndSendCard(
                    pasteText = viewModel.pasteText,
                    onTextChange = viewModel::onPasteTextChanged,
                    onPasteFromClipboard = { viewModel.pasteFromClipboard(clipboardManager) },
                    onSend = viewModel::sendPasteText
                )

                Spacer(modifier = Modifier.height(12.dp))

                Text(text = "📋 Clipboard Journal (last 10)", color = SyncColors.Subtext, fontSize = 13.sp, fontWeight = FontWeight.Medium)
                Spacer(modifier = Modifier.height(6.dp))

                LazyColumn(modifier = Modifier.fillMaxSize(), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    items(items = clipboardItems, key = { it.clipboardId }) { item ->
                        ClipboardHistoryCard(
                            item = item,
                            onCopy = { text -> viewModel.copyToClipboard(clipboardManager, text) }
                        )
                    }
                    if (clipboardItems.isEmpty()) { item { ClipboardEmptyState() } }
                }
            } else {
                // ══ FILE TRANSFERS VIEW ══
                FileTransferActionsRow(
                    onPickPhotos = {
                        photoPickerLauncher.launch(PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageAndVideo))
                    },
                    onPickDocs = { docPickerLauncher.launch(arrayOf("*/*")) }
                )

                Spacer(modifier = Modifier.height(10.dp))

                StorageSettingsCard(
                    storagePathDescription = viewModel.storagePathDescription,
                    onChangeFolder = { folderPickerLauncher.launch(null) },
                    onResetDefault = viewModel::resetStorageToDefault
                )

                Spacer(modifier = Modifier.height(12.dp))

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Text(
                        text = "📁 Transfer Activity",
                        color = SyncColors.Subtext,
                        fontSize = 13.sp,
                        fontWeight = FontWeight.Medium
                    )
                    Surface(
                        color = SyncColors.Surface1,
                        shape = RoundedCornerShape(14.dp),
                        modifier = Modifier
                            .clip(RoundedCornerShape(14.dp))
                            .clickable { showHelpGuide = true }
                    ) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            modifier = Modifier.padding(horizontal = 10.dp, vertical = 4.dp)
                        ) {
                            Text(
                                text = "Quick Share & Limits",
                                color = SyncColors.Text,
                                fontSize = 11.sp,
                                fontWeight = FontWeight.Medium
                            )
                            Spacer(modifier = Modifier.width(5.dp))
                            Icon(
                                imageVector = Icons.AutoMirrored.Filled.HelpOutline,
                                contentDescription = "User Guide & Transfer Limits",
                                tint = SyncColors.Mauve,
                                modifier = Modifier.size(16.dp)
                            )
                        }
                    }
                }
                Spacer(modifier = Modifier.height(6.dp))

                LazyColumn(modifier = Modifier.fillMaxSize(), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    items(items = transferItems, key = { it.transferId }) { item ->
                        TransferHistoryCard(
                            item = item,
                            activeProgress = activeProgressMap[item.transferId],
                            onOpen = { openFile(context, it) }
                        )
                    }
                    if (transferItems.isEmpty()) { item { TransferEmptyState() } }
                }
            }
        }
    }

    // ── Trusted Devices popup ──
    if (showTrustedDevices) {
        AlertDialog(
            onDismissRequest = { showTrustedDevices = false },
            containerColor = SyncColors.Surface0,
            title = { Text("🔐 Trusted Devices", color = SyncColors.Text, fontWeight = FontWeight.Bold, fontSize = 16.sp) },
            text = {
                Column {
                    if (trustedDevices.isEmpty()) {
                        Text("No trusted devices yet. Approve a phone or PC pairing request to add one.", color = SyncColors.Subtext, fontSize = 13.sp)
                    } else {
                        trustedDevices.forEach { device ->
                            Row(
                                modifier = Modifier.fillMaxWidth().padding(vertical = 6.dp),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(device.deviceName, color = SyncColors.Text, fontWeight = FontWeight.SemiBold, fontSize = 13.sp)
                                    Text("ID: ${device.deviceId.take(8)}…", color = SyncColors.Subtext, fontSize = 10.sp)
                                }
                                TextButton(onClick = { viewModel.revokeTrustedDevice(device.deviceId) }) {
                                    Text("Revoke", color = SyncColors.Red, fontSize = 12.sp)
                                }
                            }
                            HorizontalDivider(color = SyncColors.Surface1)
                        }
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = { showTrustedDevices = false }) { Text("Done", color = SyncColors.Mauve) }
            }
        )
    }

    // ── Available Devices picker (M3) ──
    if (showAvailableDevices && connectionRequest == null) {
        val isConnecting = viewModel.connectingPeerIp != null
        AlertDialog(
            onDismissRequest = {
                if (!isConnecting) {
                    viewModel.clearConnectError()
                    showAvailableDevices = false
                }
            },
            containerColor = SyncColors.Surface0,
            title = { Text("📡 Available Devices", color = SyncColors.Text, fontWeight = FontWeight.Bold, fontSize = 16.sp) },
            text = {
                Column {
                    if (viewModel.isScanning) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            CircularProgressIndicator(modifier = Modifier.size(16.dp), color = SyncColors.Mauve, strokeWidth = 2.dp)
                            Spacer(Modifier.width(8.dp))
                            Text("Scanning network…", color = SyncColors.Subtext, fontSize = 13.sp)
                        }
                    } else if (viewModel.discoveredDevices.isEmpty()) {
                        Text("No devices found. Make sure peer DeviceSync is running on the same Wi-Fi or hotspot.", color = SyncColors.Subtext, fontSize = 13.sp)
                    } else {
                        viewModel.discoveredDevices.forEach { device ->
                            val icon = if (device.platform == "windows") "💻" else "📱"
                            val rowConnecting = viewModel.connectingPeerIp == device.ip
                            Row(
                                modifier = Modifier.fillMaxWidth().padding(vertical = 6.dp),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Column(modifier = Modifier.weight(1f)) {
                                    Text("$icon ${device.name}", color = SyncColors.Text, fontWeight = FontWeight.SemiBold, fontSize = 13.sp)
                                    Text(device.ip, color = SyncColors.Subtext, fontSize = 10.sp)
                                }
                                if (rowConnecting) {
                                    CircularProgressIndicator(
                                        modifier = Modifier.size(18.dp).padding(end = 4.dp),
                                        color = SyncColors.Green,
                                        strokeWidth = 2.dp
                                    )
                                } else {
                                    TextButton(
                                        enabled = !isConnecting,
                                        onClick = {
                                            viewModel.connectToDiscoveredDevice(device) { ok ->
                                                showAvailableDevices = false
                                                val msg = if (ok) {
                                                    "Connected to ${device.name} ✓"
                                                } else {
                                                    viewModel.connectError ?: "Could not connect to ${device.name}"
                                                }
                                                coroutineScope.launch {
                                                    snackbarHostState.showSnackbar(
                                                        message = msg,
                                                        actionLabel = if (ok) null else "ERROR",
                                                        duration = SnackbarDuration.Short
                                                    )
                                                }
                                            }
                                        }
                                    ) {
                                        Text(
                                            "Connect",
                                            color = if (isConnecting) SyncColors.Overlay else SyncColors.Green,
                                            fontWeight = FontWeight.SemiBold,
                                            fontSize = 12.sp
                                        )
                                    }
                                }
                            }
                            HorizontalDivider(color = SyncColors.Surface1)
                        }
                    }

                    if (isConnecting) {
                        Spacer(Modifier.height(10.dp))
                        Text(
                            "Connecting to ${viewModel.connectingPeerIp}… Approve pairing on the other device if prompted.",
                            color = SyncColors.Mauve,
                            fontSize = 11.sp
                        )
                    }

                    viewModel.connectError?.let { err ->
                        Spacer(Modifier.height(10.dp))
                        Text(err, color = SyncColors.Red, fontSize = 12.sp)
                    }
                }
            },
            confirmButton = {
                TextButton(
                    onClick = {
                        viewModel.clearConnectError()
                        viewModel.scanForDevices()
                    },
                    enabled = !viewModel.isScanning && !isConnecting
                ) {
                    Text("🔄 Rescan", color = if (!viewModel.isScanning && !isConnecting) SyncColors.Blue else SyncColors.Overlay)
                }
            },
            dismissButton = {
                TextButton(
                    enabled = !isConnecting,
                    onClick = {
                        viewModel.clearConnectError()
                        showAvailableDevices = false
                    }
                ) { Text("Close", color = SyncColors.Mauve) }
            }
        )
    }

    // ── Settings dialog (M4) ──
    if (showSettings) {
        var nameInput by remember { mutableStateOf(viewModel.deviceName) }
        AlertDialog(
            onDismissRequest = { showSettings = false },
            containerColor = SyncColors.Surface0,
            title = { Text("⚙️ Settings", color = SyncColors.Text, fontWeight = FontWeight.Bold, fontSize = 16.sp) },
            text = {
                Column(
                    verticalArrangement = Arrangement.spacedBy(12.dp),
                    modifier = Modifier.verticalScroll(rememberScrollState())
                ) {
                    Text("Device Display Name", color = SyncColors.Subtext, fontSize = 12.sp)
                    OutlinedTextField(
                        value = nameInput,
                        onValueChange = { nameInput = it },
                        singleLine = true,
                        placeholder = { Text("e.g. My Galaxy S24", color = SyncColors.Overlay) },
                        colors = OutlinedTextFieldDefaults.colors(
                            focusedBorderColor = SyncColors.Mauve,
                            unfocusedBorderColor = SyncColors.Surface1,
                            focusedTextColor = SyncColors.Text,
                            unfocusedTextColor = SyncColors.Text
                        ),
                        modifier = Modifier.fillMaxWidth()
                    )
                    HorizontalDivider(color = SyncColors.Surface1)
                    Text("Storage Location", color = SyncColors.Subtext, fontSize = 12.sp)
                    Text(viewModel.storagePathDescription, color = SyncColors.Blue, fontSize = 12.sp)

                    NotificationMirroringSettingsSection(
                        ownFingerprint = viewModel.ownIdentityFingerprint,
                        permissionGranted = viewModel.isNotificationAccessGranted,
                        listenerBound = viewModel.isNotificationListenerBound,
                        mirroringEnabled = viewModel.mirroringEnabled,
                        mirrorAllApps = viewModel.mirrorAllApps,
                        onToggleMirroring = { viewModel.setNotificationMirroringEnabled(it) },
                        onToggleMirrorAll = { viewModel.setMirrorAllAppsEnabled(it) },
                        onOpenPermissionSettings = { viewModel.openNotificationAccessSettings() },
                        onOpenAppInfo = { viewModel.openAppInfoRestrictedSettings() },
                        onOpenAppsPicker = {
                            viewModel.loadMirrorableApps()
                            showMirroredApps = true
                        },
                        onSendTestNotification = { viewModel.sendTestMirrorNotification() }
                    )
                }
            },
            confirmButton = {
                TextButton(onClick = {
                    viewModel.updateDeviceName(nameInput)
                    showSettings = false
                }) { Text("Save", color = SyncColors.Green) }
            },
            dismissButton = {
                TextButton(onClick = { showSettings = false }) { Text("Cancel", color = SyncColors.Overlay) }
            }
        )
    }

    if (showHelpGuide) {
        HelpGuideDialog(onDismiss = { showHelpGuide = false })
    }

    if (showMirroredApps) {
        var searchQuery by remember { mutableStateOf("") }
        ModalBottomSheet(
            onDismissRequest = { showMirroredApps = false },
            containerColor = SyncColors.Surface0
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 16.dp, vertical = 8.dp)
            ) {
                Text(
                    "Mirrored Apps",
                    color = SyncColors.Text,
                    fontWeight = FontWeight.Bold,
                    fontSize = 17.sp
                )
                Text(
                    "Selected apps mirror active notifications (read-only) to connected Windows PCs.",
                    color = SyncColors.Subtext,
                    fontSize = 12.sp
                )
                Spacer(modifier = Modifier.height(10.dp))
                OutlinedTextField(
                    value = searchQuery,
                    onValueChange = { searchQuery = it },
                    singleLine = true,
                    placeholder = { Text("Search installed or seen apps...", color = SyncColors.Overlay) },
                    colors = OutlinedTextFieldDefaults.colors(
                        focusedBorderColor = SyncColors.Mauve,
                        unfocusedBorderColor = SyncColors.Surface1,
                        focusedTextColor = SyncColors.Text,
                        unfocusedTextColor = SyncColors.Text
                    ),
                    modifier = Modifier.fillMaxWidth()
                )
                Spacer(modifier = Modifier.height(8.dp))

                if (viewModel.isLoadingMirrorApps) {
                    Box(modifier = Modifier.fillMaxWidth().padding(24.dp), contentAlignment = Alignment.Center) {
                        CircularProgressIndicator(color = SyncColors.Mauve)
                    }
                } else {
                    val q = searchQuery.trim().lowercase()
                    val filtered = if (q.isEmpty()) viewModel.mirrorableApps
                    else viewModel.mirrorableApps.filter {
                        it.appName.lowercase().contains(q) || it.packageName.lowercase().contains(q)
                    }
                    LazyColumn(modifier = Modifier.fillMaxWidth().heightIn(max = 380.dp)) {
                        items(filtered, key = { it.packageName }) { appInfo ->
                            Row(
                                verticalAlignment = Alignment.CenterVertically,
                                modifier = Modifier.fillMaxWidth().padding(vertical = 6.dp)
                            ) {
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = appInfo.appName,
                                        color = SyncColors.Text,
                                        fontWeight = FontWeight.Medium,
                                        fontSize = 14.sp,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                    Text(
                                        text = appInfo.packageName + if (appInfo.isDefaultEligible) " \u00B7 Default" else "",
                                        color = SyncColors.Subtext,
                                        fontSize = 11.sp,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                }
                                Switch(
                                    checked = appInfo.isMirrored,
                                    onCheckedChange = { enabled ->
                                        viewModel.toggleAppMirroring(appInfo.packageName, enabled)
                                    }
                                )
                            }
                        }
                    }
                }
                Spacer(modifier = Modifier.height(16.dp))
            }
        }
    }
}

private fun openFile(context: Context, item: TransferItem) {
    val pathString = item.localUriOrPath ?: return
    try {
        val uri = Uri.parse(pathString)
        val viewIntent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, item.mimeType)
            flags = Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK
        }
        context.startActivity(viewIntent)
    } catch (e: Exception) {
        Log.e("SyncScreen", "Unable to open file ${item.fileName}", e)
        android.widget.Toast.makeText(
            context,
            "Cannot open ${item.fileName} (no compatible app or file moved)",
            android.widget.Toast.LENGTH_SHORT
        ).show()
    }
}
