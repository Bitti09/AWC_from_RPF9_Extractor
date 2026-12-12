package org.awctool.radio

import android.content.Context
import android.media.AudioAttributes as PlatformAudioAttributes
import android.media.AudioDeviceInfo
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioMixerAttributes
import android.os.Build
import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes as Media3AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.DefaultRenderersFactory
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.audio.DefaultAudioSink

/**
 * Central high-fidelity audio configuration for AWC-Radio(next):
 * - 32-bit float output in Media3 DefaultAudioSink (setEnableFloatOutput = true)
 * - Optional 32-bit float Opus stem decoding
 * - Optional Android 14+ (API 34+) Bit-Perfect USB DAC mixer bypass (MIXER_BEHAVIOR_BIT_PERFECT)
 * - Optional Android 12L+ (API 32+) Pure Stereo spatializer bypass (SPATIALIZATION_BEHAVIOR_NEVER)
 * - Optional Zero-Reencode 32-bit Float WAV mix cache vs compact 192 kbps Opus/Ogg cache
 * - Active output device inspection for Settings (Bluetooth A2DP / LE Audio / USB DAC / Wired / Speaker)
 */
object AudioConfig {
    const val PREF_FLOAT_DECODE = "floatDecode"
    const val PREF_BIT_PERFECT_USB = "bitPerfectUsb"
    const val PREF_PURE_STEREO = "pureStereo"
    const val PREF_ZERO_REENCODE_CACHE = "zeroReencodeCache"
    const val PREF_LIVE_MIX = "liveMix"

    @JvmStatic
    fun floatDecode(c: Context): Boolean =
        c.getSharedPreferences(RadioService.PREFS, Context.MODE_PRIVATE)
            .getBoolean(PREF_FLOAT_DECODE, false)

    /**
     * When on (default), interactive score pieces always play through the live on-device mixer
     * (ScoreMixPlayer); the disk cache is then only written for faster later starts and used as
     * the battery-saver fallback. When off, a cached mix file is played directly when present.
     */
    @JvmStatic
    fun liveMix(c: Context): Boolean =
        c.getSharedPreferences(RadioService.PREFS, Context.MODE_PRIVATE)
            .getBoolean(PREF_LIVE_MIX, true)

    @JvmStatic
    fun bitPerfectUsb(c: Context): Boolean =
        c.getSharedPreferences(RadioService.PREFS, Context.MODE_PRIVATE)
            .getBoolean(PREF_BIT_PERFECT_USB, false)

    @JvmStatic
    fun pureStereo(c: Context): Boolean =
        c.getSharedPreferences(RadioService.PREFS, Context.MODE_PRIVATE)
            .getBoolean(PREF_PURE_STEREO, false)

    @JvmStatic
    fun zeroReencodeCache(c: Context): Boolean =
        c.getSharedPreferences(RadioService.PREFS, Context.MODE_PRIVATE)
            .getBoolean(PREF_ZERO_REENCODE_CACHE, false)

    @JvmStatic
    fun platformAttributes(c: Context?, usage: Int): PlatformAudioAttributes {
        val b = PlatformAudioAttributes.Builder()
            .setUsage(usage)
            .setContentType(PlatformAudioAttributes.CONTENT_TYPE_MUSIC)
        if (Build.VERSION.SDK_INT >= 32 && c != null && pureStereo(c)) {
            b.setSpatializationBehavior(PlatformAudioAttributes.SPATIALIZATION_BEHAVIOR_NEVER)
        }
        return b.build()
    }

    @JvmStatic
    fun media3Attributes(c: Context?, usage: Int): Media3AudioAttributes {
        val m3Usage = if (usage == PlatformAudioAttributes.USAGE_ALARM) C.USAGE_ALARM else C.USAGE_MEDIA
        val b = Media3AudioAttributes.Builder()
            .setUsage(m3Usage)
            .setContentType(C.AUDIO_CONTENT_TYPE_MUSIC)
        if (Build.VERSION.SDK_INT >= 32 && c != null && pureStereo(c)) {
            b.setSpatializationBehavior(C.SPATIALIZATION_BEHAVIOR_NEVER)
        }
        return b.build()
    }

    @JvmStatic
    @OptIn(UnstableApi::class)
    fun createRenderersFactory(c: Context): DefaultRenderersFactory {
        return object : DefaultRenderersFactory(c.applicationContext) {
            override fun buildAudioSink(
                context: Context,
                enableFloatOutput: Boolean,
                enableAudioTrackPlaybackParams: Boolean
            ): AudioSink {
                // Keep the float pipeline (32-bit IEEE float into AudioTrack — the framework mixer
                // is float internally, so this is the highest-fidelity app-side path) and pass the
                // playback-params flag through so speed changes use the platform AudioTrack
                // instead of falling back to a resampling fallback sink. Audio offload stays off
                // (the DefaultAudioSink default): offload would route compressed audio through the
                // DSP and bypass float output and the bit-perfect mixer path.
                return DefaultAudioSink.Builder(context)
                    .setEnableFloatOutput(true)
                    .setEnableAudioTrackPlaybackParams(enableAudioTrackPlaybackParams)
                    .build()
            }
        }
    }

    /**
     * On Android 14+ (API 34+), request MIXER_BEHAVIOR_BIT_PERFECT for a connected USB-C DAC
     * when the user enables Bit-Perfect USB DAC mode. Clears preference when disabled.
     */
    @JvmStatic
    fun syncBitPerfectUsb(c: Context, usage: Int) {
        if (Build.VERSION.SDK_INT < 34) return
        val am = c.getSystemService(Context.AUDIO_SERVICE) as? AudioManager ?: return
        val usb = findUsbOutput(am) ?: return
        val attrs = platformAttributes(c, usage)
        try {
            if (!bitPerfectUsb(c)) {
                am.clearPreferredMixerAttributes(attrs, usb)
                return
            }
            val supported = am.getSupportedMixerAttributes(usb)
            val best = supported
                .filter { it.mixerBehavior == AudioMixerAttributes.MIXER_BEHAVIOR_BIT_PERFECT }
                .filter { it.format.sampleRate == ScoreMix.RATE && it.format.channelCount == 2 }
                .maxByOrNull { encodingRank(it.format.encoding) }
                ?: supported.firstOrNull {
                    it.mixerBehavior == AudioMixerAttributes.MIXER_BEHAVIOR_BIT_PERFECT &&
                        it.format.sampleRate == ScoreMix.RATE
                }
            if (best != null) {
                val ok = am.setPreferredMixerAttributes(attrs, usb, best)
                AppLog.d("AudioConfig: Bit-Perfect USB DAC (${usb.productName}) -> $ok (${best.format})")
            } else {
                AppLog.d("AudioConfig: USB DAC (${usb.productName}) does not expose 48 kHz bit-perfect mixer")
            }
        } catch (e: RuntimeException) {
            AppLog.d("AudioConfig: bit-perfect USB setup failed: $e")
        }
    }

    private fun encodingRank(enc: Int): Int = when (enc) {
        AudioFormat.ENCODING_PCM_FLOAT -> 4
        AudioFormat.ENCODING_PCM_32BIT -> 3
        AudioFormat.ENCODING_PCM_24BIT_PACKED -> 2
        AudioFormat.ENCODING_PCM_16BIT -> 1
        else -> 0
    }

    private fun findUsbOutput(am: AudioManager): AudioDeviceInfo? =
        am.getDevices(AudioManager.GET_DEVICES_OUTPUTS).firstOrNull {
            it.type == AudioDeviceInfo.TYPE_USB_DEVICE || it.type == AudioDeviceInfo.TYPE_USB_HEADSET
        }

    /** Returns the connected USB DAC when Bit-Perfect USB mode is enabled, or null. */
    @JvmStatic
    fun preferredUsbOutput(c: Context): AudioDeviceInfo? {
        if (!bitPerfectUsb(c)) return null
        val am = c.getSystemService(Context.AUDIO_SERVICE) as? AudioManager ?: return null
        return findUsbOutput(am)
    }

    /** Human-readable description of the highest-priority active audio output route. */
    @JvmStatic
    fun describeActiveOutput(c: Context): String {
        val am = c.getSystemService(Context.AUDIO_SERVICE) as? AudioManager ?: return "Speaker"
        val outs = am.getDevices(AudioManager.GET_DEVICES_OUTPUTS)
        val usb = outs.firstOrNull {
            it.type == AudioDeviceInfo.TYPE_USB_DEVICE || it.type == AudioDeviceInfo.TYPE_USB_HEADSET
        }
        if (usb != null) {
            val name = usb.productName?.toString()?.takeIf { it.isNotBlank() } ?: "USB Audio"
            return "USB DAC · $name"
        }
        if (Build.VERSION.SDK_INT >= 31) {
            val ble = outs.firstOrNull {
                it.type == AudioDeviceInfo.TYPE_BLE_HEADSET || it.type == AudioDeviceInfo.TYPE_BLE_SPEAKER
            }
            if (ble != null) {
                val name = ble.productName?.toString()?.takeIf { it.isNotBlank() } ?: "LE Audio"
                return "BT LE Audio · $name"
            }
        }
        val a2dp = outs.firstOrNull { it.type == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP }
        if (a2dp != null) {
            val name = a2dp.productName?.toString()?.takeIf { it.isNotBlank() } ?: "Bluetooth"
            return "Bluetooth A2DP · $name"
        }
        val wired = outs.firstOrNull {
            it.type == AudioDeviceInfo.TYPE_WIRED_HEADPHONES || it.type == AudioDeviceInfo.TYPE_WIRED_HEADSET
        }
        if (wired != null) return "Wired headphones"
        return "Phone speaker"
    }
}
