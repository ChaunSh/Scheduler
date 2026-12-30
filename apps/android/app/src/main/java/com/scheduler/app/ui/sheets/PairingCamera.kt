package com.scheduler.app.ui.sheets

import android.Manifest
import android.annotation.SuppressLint
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.ImageFormat
import android.graphics.Matrix
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.media.ImageReader
import android.os.Handler
import android.os.HandlerThread
import android.view.Surface
import android.view.TextureView
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.widthIn
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.google.zxing.BinaryBitmap
import com.google.zxing.PlanarYUVLuminanceSource
import com.google.zxing.ReaderException
import com.google.zxing.common.HybridBinarizer
import com.google.zxing.qrcode.QRCodeReader

@Composable
fun PairingCamera(onRead: (String) -> Unit, onFailure: () -> Unit) {
    val owner = LocalLifecycleOwner.current
    val context = LocalContext.current
    val preview = remember { TextureView(context) }
    AndroidView(factory = { preview }, modifier = Modifier.widthIn(max = 360.dp)
        .fillMaxWidth().aspectRatio(1f).clip(MaterialTheme.shapes.large))
    DisposableEffect(owner, preview) {
        var camera: CameraSession? = null
        fun stop() { camera?.close(); camera = null }
        fun start() {
            if (camera == null && preview.isAvailable && owner.lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)) {
                camera = CameraSession(preview, onRead, onFailure).also { it.start() }
            }
        }
        preview.surfaceTextureListener = object : TextureView.SurfaceTextureListener {
            override fun onSurfaceTextureAvailable(s: SurfaceTexture, w: Int, h: Int) = start()
            override fun onSurfaceTextureSizeChanged(s: SurfaceTexture, w: Int, h: Int) = Unit
            override fun onSurfaceTextureUpdated(s: SurfaceTexture) = Unit
            override fun onSurfaceTextureDestroyed(s: SurfaceTexture): Boolean { stop(); return true }
        }
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) start()
            if (event == Lifecycle.Event.ON_PAUSE) stop()
        }
        owner.lifecycle.addObserver(observer)
        start()
        onDispose {
            owner.lifecycle.removeObserver(observer)
            preview.surfaceTextureListener = null
            stop()
        }
    }
}

// Decode luminance on a camera thread. No frames or tickets are saved to disk.
private class CameraSession(
    private val view: TextureView,
    private val onRead: (String) -> Unit,
    private val onFailure: () -> Unit,
) {
    private val thread = HandlerThread("PairingPreview").apply { start() }
    private val handler = Handler(thread.looper)
    private val decoder = QRCodeReader()
    private var camera: CameraDevice? = null
    private var reader: ImageReader? = null
    private var surface: Surface? = null
    private var lastFrame = 0L
    @Volatile private var closed = false
    private var delivered = false

    private fun finish(value: String? = null) {
        if (closed || delivered) return
        delivered = true
        view.post { if (!closed) { if (value == null) onFailure() else onRead(value) } }
    }

    @SuppressLint("MissingPermission")
    @Suppress("DEPRECATION")
    fun start() {
        val source = view.surfaceTexture ?: return
        handler.post {
            if (closed) return@post
            try {
                val ctx = view.context
                if (ctx.checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) return@post finish()
                val manager = ctx.getSystemService(Context.CAMERA_SERVICE) as CameraManager
                val id = manager.cameraIdList.firstOrNull {
                    manager.getCameraCharacteristics(it)[CameraCharacteristics.LENS_FACING] == CameraCharacteristics.LENS_FACING_BACK
                } ?: manager.cameraIdList.first()
                val map = manager.getCameraCharacteristics(id)[CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP]!!
                val previews = map.getOutputSizes(SurfaceTexture::class.java).toSet()
                val size = map.getOutputSizes(ImageFormat.YUV_420_888).filter { it in previews }
                    .minBy { kotlin.math.abs(it.width - 1280) }
                source.setDefaultBufferSize(size.width, size.height)
                // The preview is square. Center crop the camera buffer so a
                // square code stays square when the display rotates.
                val sensor = manager.getCameraCharacteristics(id)[CameraCharacteristics.SENSOR_ORIENTATION] ?: 0
                view.post previewLayout@{
                    if (closed || view.width == 0 || view.height == 0) return@previewLayout
                    val angle = (view.display?.rotation ?: 0) * 90
                    val ratio = if (sensor % 180 == 0) size.width.toFloat() / size.height
                        else size.height.toFloat() / size.width
                    val x = view.width / 2f
                    val y = view.height / 2f
                    view.setTransform(Matrix().apply {
                        setScale(maxOf(1f, ratio), maxOf(1f, 1f / ratio), x, y)
                        postRotate(-angle.toFloat(), x, y)
                    })
                }
                val preview = Surface(source).also { surface = it }
                val frames = ImageReader.newInstance(size.width, size.height, ImageFormat.YUV_420_888, 2)
                reader = frames
                frames.setOnImageAvailableListener({ stream ->
                    if (!closed) stream.acquireLatestImage()?.use { image ->
                        if (delivered || image.timestamp - lastFrame < 180_000_000L) return@use
                        lastFrame = image.timestamp
                        val plane = image.planes.first()
                        val bytes = ByteArray(plane.buffer.remaining())
                        plane.buffer.get(bytes)
                        try {
                            finish(readQrFrame(decoder, bytes, plane.rowStride, image.width, image.height))
                        } catch (_: ReaderException) {
                            // The next frame may be in focus.
                        } finally { decoder.reset() }
                    }
                }, handler)
                manager.openCamera(id, object : CameraDevice.StateCallback() {
                    override fun onDisconnected(device: CameraDevice) { device.close(); finish() }
                    override fun onError(device: CameraDevice, error: Int) { device.close(); finish() }
                    override fun onOpened(device: CameraDevice) {
                        if (closed) return device.close()
                        camera = device
                        try {
                            device.createCaptureSession(listOf(preview, frames.surface), object : CameraCaptureSession.StateCallback() {
                                override fun onConfigureFailed(session: CameraCaptureSession) = finish()
                                override fun onConfigured(session: CameraCaptureSession) {
                                    if (closed) return session.close()
                                    try {
                                        val request = device.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW).apply {
                                            addTarget(preview)
                                            addTarget(frames.surface)
                                            set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE)
                                        }
                                        session.setRepeatingRequest(request.build(), null, handler)
                                    } catch (_: Exception) { finish() }
                                }
                            }, handler)
                        } catch (_: Exception) { finish() }
                    }
                }, handler)
            } catch (_: Exception) { finish() }
        }
    }

    fun close() {
        closed = true
        handler.post {
            camera?.close()
            reader?.close()
            surface?.release()
            thread.quitSafely()
        }
    }
}

internal fun readQrFrame(decoder: QRCodeReader, bytes: ByteArray, stride: Int, width: Int, height: Int): String {
    val y = PlanarYUVLuminanceSource(bytes, stride, height, 0, 0, width, height, false)
    return decoder.decode(BinaryBitmap(HybridBinarizer(y))).text
}
