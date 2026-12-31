package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.PipedInputStream
import java.io.PipedOutputStream
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

class AgentStreamReconnectTest {

    private fun blockingStream(route: AgentLink.Route): Pair<AgentLink.Stream, PipedOutputStream> {
        val out = PipedOutputStream()
        val input = PipedInputStream(out)
        val reply = AgentLink.Reply(200, "text/event-stream", input)
        return AgentLink.Stream(route, reply, "pc-1") to out
    }

    @Test
    fun reconnectDuringRetrySleepConsumesFlagBeforeNextAttempt() {
        val attempts = AtomicInteger(0)
        val opened = CountDownLatch(1)
        val secondAttemptFailed = CountDownLatch(1)
        val openEvents = AtomicInteger(0)
        var out: PipedOutputStream? = null

        val stream = AgentStream(
            link = null,
            retryMinMs = 30_000L,
            retryMaxMs = 30_000L,
            minReconnectGapNs = 50_000_000L,
            openStream = { _, _, _ ->
                if (attempts.incrementAndGet() == 1) {
                    secondAttemptFailed.countDown()
                    null // fail once to enter long retry sleep
                } else {
                    val (s, o) = blockingStream(AgentLink.Route.USB)
                    out = o
                    s
                }
            },
        ) { event, _ ->
            if (event == "open") {
                openEvents.incrementAndGet()
                opened.countDown()
            }
        }

        try {
            stream.start()
            assertTrue("first attempt should run", secondAttemptFailed.await(2, TimeUnit.SECONDS))
            Thread.sleep(100) // ensure worker is parked in retry sleep
            stream.reconnectNow()
            assertTrue("second attempt should open and stay open", opened.await(2, TimeUnit.SECONDS))
            Thread.sleep(200)
            assertEquals("must not close and reopen the connection that satisfied reconnectNow()", 2, attempts.get())
            assertEquals(1, openEvents.get())
            assertEquals(AgentLink.Route.USB, stream.activeRoute)
        } finally {
            stream.stop()
            try { out?.close() } catch (_: Exception) {}
        }
    }

    @Test
    fun reconnectInsideCooldownIsDeferredNotDropped() {
        val attempts = AtomicInteger(0)
        val firstOpen = CountDownLatch(1)
        val secondOpen = CountDownLatch(1)
        val thirdOpen = CountDownLatch(1)
        val outs = mutableListOf<PipedOutputStream>()
        val openTimesMs = mutableListOf<Long>()

        val stream = AgentStream(
            link = null,
            retryMinMs = 1_000L,
            retryMaxMs = 1_000L,
            minReconnectGapNs = 250_000_000L, // 250 ms cooldown for fast test
            openStream = { _, _, _ ->
                val n = attempts.incrementAndGet()
                val route = if (n == 2) AgentLink.Route.USB else AgentLink.Route.WIFI
                val (s, o) = blockingStream(route)
                synchronized(outs) { outs.add(o) }
                s
            },
        ) { event, _ ->
            if (event == "open") {
                synchronized(openTimesMs) { openTimesMs.add(System.nanoTime() / 1_000_000L) }
                when (attempts.get()) {
                    1 -> firstOpen.countDown()
                    2 -> secondOpen.countDown()
                    3 -> thirdOpen.countDown()
                }
            }
        }

        try {
            stream.start()
            assertTrue("initial Wi-Fi stream should open", firstOpen.await(2, TimeUnit.SECONDS))

            // Simulate plug-in immediately followed by unplug inside the cooldown window.
            stream.reconnectNow()
            assertTrue("second (USB) stream should open immediately", secondOpen.await(2, TimeUnit.SECONDS))
            stream.reconnectNow() // inside 250 ms cooldown: must be deferred, not dropped

            assertTrue("deferred third (Wi-Fi) stream should open after cooldown", thirdOpen.await(3, TimeUnit.SECONDS))
            assertEquals(AgentLink.Route.WIFI, stream.activeRoute)
            val gapMs = synchronized(openTimesMs) { openTimesMs[2] - openTimesMs[1] }
            assertTrue("deferred reconnect should wait for cooldown (got ${gapMs}ms)", gapMs >= 200L)
        } finally {
            stream.stop()
            synchronized(outs) { outs.forEach { try { it.close() } catch (_: Exception) {} } }
        }
    }

    @Test
    fun stopClearsActiveRoute() {
        val opened = CountDownLatch(1)
        val stream = AgentStream(
            link = null,
            openStream = { _, _, _ ->
                val reply = AgentLink.Reply(200, "text/event-stream", ByteArrayInputStream(ByteArray(0)))
                AgentLink.Stream(AgentLink.Route.WIFI, reply, "pc-1")
            },
        ) { event, _ ->
            if (event == "open") opened.countDown()
        }

        try {
            stream.start()
            assertTrue(opened.await(2, TimeUnit.SECONDS))
            stream.stop()
            assertNull(stream.activeRoute)
        } finally {
            stream.stop()
        }
    }
}
