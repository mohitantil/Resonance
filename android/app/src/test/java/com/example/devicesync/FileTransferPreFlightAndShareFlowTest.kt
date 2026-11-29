package com.example.devicesync

import com.example.devicesync.ui.viewmodel.RegisteredTransferSummary
import com.example.devicesync.ui.viewmodel.ShareFlowLogic
import com.example.devicesync.ui.viewmodel.ShareReceiverCoordinator
import com.example.devicesync.ui.viewmodel.ShareUiState
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class FileTransferPreFlightAndShareFlowTest {

    private val threshold = FileTransferManager.WIFI_SAFE_ENCRYPTED_THRESHOLD
    private val maxBytes = FileTransferManager.MAX_TRANSFER_BYTES

    @Test
    fun `evaluatePreFlightSizes returns Ready at or below 500MB on shared wifi`() {
        val decision = FileTransferManager.evaluatePreFlightSizes(
            files = listOf(FileTransferManager.PreFlightFileMeta("archive.zip", threshold)),
            isHotspotMode = false
        )
        assertEquals(FileTransferManager.PreFlightDecision.Ready(threshold, false), decision)
    }

    @Test
    fun `evaluatePreFlightSizes warns above 500MB on shared wifi including multi-file sum`() {
        val singleOver = FileTransferManager.evaluatePreFlightSizes(
            files = listOf(FileTransferManager.PreFlightFileMeta("movie.mp4", threshold + 1L)),
            isHotspotMode = false
        )
        assertEquals(FileTransferManager.PreFlightDecision.WarnSwitchToHotspot(threshold + 1L), singleOver)

        val multiHalf = 300L * 1024L * 1024L
        val multiOver = FileTransferManager.evaluatePreFlightSizes(
            files = listOf(
                FileTransferManager.PreFlightFileMeta("part1.bin", multiHalf),
                FileTransferManager.PreFlightFileMeta("part2.bin", multiHalf)
            ),
            isHotspotMode = false
        )
        assertEquals(FileTransferManager.PreFlightDecision.WarnSwitchToHotspot(multiHalf * 2L), multiOver)
    }

    @Test
    fun `evaluatePreFlightSizes allows over 500MB on hotspot without warning`() {
        val size = 2L * 1024L * 1024L * 1024L
        val decision = FileTransferManager.evaluatePreFlightSizes(
            files = listOf(FileTransferManager.PreFlightFileMeta("iso.img", size)),
            isHotspotMode = true
        )
        assertEquals(FileTransferManager.PreFlightDecision.Ready(size, true), decision)
    }

    @Test
    fun `evaluatePreFlightSizes allows exact 5GB and rejects 5GB plus 1 byte`() {
        val exactMax = FileTransferManager.evaluatePreFlightSizes(
            files = listOf(FileTransferManager.PreFlightFileMeta("exact5g.bin", maxBytes)),
            isHotspotMode = true
        )
        assertEquals(FileTransferManager.PreFlightDecision.Ready(maxBytes, true), exactMax)

        val overMax = FileTransferManager.evaluatePreFlightSizes(
            files = listOf(FileTransferManager.PreFlightFileMeta("tooBig.bin", maxBytes + 1L)),
            isHotspotMode = true
        )
        assertEquals(
            FileTransferManager.PreFlightDecision.RejectedExceedsMax("tooBig.bin", maxBytes + 1L),
            overMax
        )
    }

    @Test
    fun `evaluatePreFlightSizes ignores negative unknown file sizes in sum`() {
        val decision = FileTransferManager.evaluatePreFlightSizes(
            files = listOf(
                FileTransferManager.PreFlightFileMeta("unknown.bin", -1L),
                FileTransferManager.PreFlightFileMeta("small.txt", 1024L)
            ),
            isHotspotMode = false
        )
        assertEquals(FileTransferManager.PreFlightDecision.Ready(1024L, false), decision)
    }

    @Test
    fun `WarnSwitchToHotspot pauses before service start or transfer registration and confirms cleanly`() = runBlocking {
        val events = mutableListOf<String>()
        val files = listOf(FileTransferManager.PreFlightFileMeta("big_video.mp4", threshold + 1024L))

        val coordinator = ShareReceiverCoordinator<List<FileTransferManager.PreFlightFileMeta>>(
            ensureServiceRunning = { events.add("start_service") },
            evaluatePreFlight = { input -> FileTransferManager.evaluatePreFlightSizes(input, isHotspotMode = false) },
            registerTransfers = { input, isHotspot ->
                events.add("register:$isHotspot")
                input.map { RegisteredTransferSummary(it.name, it.sizeBytes) }
            }
        )

        val initialState = coordinator.handleFileShare(files)
        assertTrue(initialState is ShareUiState.AwaitingHotspotConfirmation)
        assertEquals(emptyList<String>(), events)

        val confirmedState = coordinator.confirmHotspotWarning()
        assertTrue(confirmedState is ShareUiState.Completed)
        val completed = confirmedState as ShareUiState.Completed
        assertTrue(completed.result.isSuccess)
        assertTrue(completed.result.shouldAutoDismiss)
        assertTrue(completed.result.detail.contains("Encrypted Wi-Fi Mode"))
        assertEquals(listOf("start_service", "register:false"), events)

        // Repeated confirmation after completion is a no-op
        coordinator.confirmHotspotWarning()
        assertEquals(listOf("start_service", "register:false"), events)
    }

    @Test
    fun `declining WarnSwitchToHotspot transitions to Cancelled without starting service or registering`() = runBlocking {
        val events = mutableListOf<String>()
        val files = listOf(FileTransferManager.PreFlightFileMeta("big_video.mp4", threshold + 1024L))

        val coordinator = ShareReceiverCoordinator<List<FileTransferManager.PreFlightFileMeta>>(
            ensureServiceRunning = { events.add("start_service") },
            evaluatePreFlight = { input -> FileTransferManager.evaluatePreFlightSizes(input, isHotspotMode = false) },
            registerTransfers = { input, isHotspot ->
                events.add("register:$isHotspot")
                input.map { RegisteredTransferSummary(it.name, it.sizeBytes) }
            }
        )

        val state = coordinator.handleFileShare(files)
        assertTrue(state is ShareUiState.AwaitingHotspotConfirmation)

        val cancelledState = coordinator.declineHotspotWarning()
        assertEquals(ShareUiState.Cancelled, cancelledState)
        assertEquals(emptyList<String>(), events)
    }

    @Test
    fun `Ready calls ensureServiceRunning before registerTransfers`() = runBlocking {
        val events = mutableListOf<String>()
        val files = listOf(FileTransferManager.PreFlightFileMeta("photo.jpg", 2048L))

        val coordinator = ShareReceiverCoordinator<List<FileTransferManager.PreFlightFileMeta>>(
            ensureServiceRunning = { events.add("start_service") },
            evaluatePreFlight = { input -> FileTransferManager.evaluatePreFlightSizes(input, isHotspotMode = true) },
            registerTransfers = { input, isHotspot ->
                events.add("register:$isHotspot")
                input.map { RegisteredTransferSummary(it.name, it.sizeBytes) }
            }
        )

        val state = coordinator.handleFileShare(files)
        assertTrue(state is ShareUiState.Completed)
        val result = (state as ShareUiState.Completed).result
        assertTrue(result.isSuccess)
        assertTrue(result.shouldAutoDismiss)
        assertFalse(result.detail.contains("Encrypted Wi-Fi Mode"))
        assertEquals(listOf("start_service", "register:true"), events)
    }

    @Test
    fun `RejectedExceedsMax does not start service or auto-dismiss`() = runBlocking {
        val events = mutableListOf<String>()
        val files = listOf(FileTransferManager.PreFlightFileMeta("huge.iso", maxBytes + 1L))

        val coordinator = ShareReceiverCoordinator<List<FileTransferManager.PreFlightFileMeta>>(
            ensureServiceRunning = { events.add("start_service") },
            evaluatePreFlight = { input -> FileTransferManager.evaluatePreFlightSizes(input, isHotspotMode = true) },
            registerTransfers = { _, _ ->
                events.add("register")
                emptyList()
            }
        )

        val state = coordinator.handleFileShare(files)
        assertTrue(state is ShareUiState.Completed)
        val result = (state as ShareUiState.Completed).result
        assertFalse(result.isSuccess)
        assertFalse(result.shouldAutoDismiss)
        assertEquals("File Exceeds 5 GB Limit", result.title)
        assertEquals(emptyList<String>(), events)
    }

    @Test
    fun `ShareFlowLogic handles empty registration and multi-file formatting`() {
        val emptyResult = ShareFlowLogic.buildTransferShareResult(emptyList(), isHotspot = true)
        assertFalse(emptyResult.isSuccess)
        assertFalse(emptyResult.shouldAutoDismiss)

        val multiResult = ShareFlowLogic.buildTransferShareResult(
            transfers = listOf(
                RegisteredTransferSummary("a.txt", 1024L),
                RegisteredTransferSummary("b.txt", 1024L),
                RegisteredTransferSummary("c.txt", 1024L)
            ),
            isHotspot = false
        )
        assertTrue(multiResult.isSuccess)
        assertEquals("3 Files Queued for PC ⚡", multiResult.title)
        assertTrue(multiResult.detail.contains("a.txt, b.txt and 1 more"))
        assertTrue(multiResult.detail.contains("Encrypted Wi-Fi Mode"))
    }
}
