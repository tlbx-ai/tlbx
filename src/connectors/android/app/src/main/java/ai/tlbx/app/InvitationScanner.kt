package ai.tlbx.app

import android.annotation.SuppressLint
import android.content.Context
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
import android.os.Looper
import android.os.SystemClock
import android.util.Size
import android.view.Surface
import android.view.TextureView
import com.google.zxing.BinaryBitmap
import com.google.zxing.DecodeHintType
import com.google.zxing.PlanarYUVLuminanceSource
import com.google.zxing.ReaderException
import com.google.zxing.common.HybridBinarizer
import com.google.zxing.qrcode.QRCodeReader
import kotlin.math.abs
import kotlin.math.max

/** Camera frames stay on the device. Read only the luminance plane and drop stale frames. */
@SuppressLint("ViewConstructor") // Constructed only after a camera permission grant.
internal class InvitationScanner(context: Context, private val result: (String?) -> Unit) :
    TextureView(context), TextureView.SurfaceTextureListener {
    private val worker = HandlerThread("tlbx-qr").apply { start() }
    private val handler = Handler(worker.looper)
    private val callbacks = Handler(Looper.getMainLooper())
    private var camera: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var reader: ImageReader? = null
    private var preview: Surface? = null
    private val decoder = QRCodeReader()
    private val hints = mapOf(DecodeHintType.TRY_HARDER to true)
    private var lastFrame = 0L
    private var pixels = ByteArray(0)
    private var size = Size(0, 0)
    @Volatile private var closed = false

    init { surfaceTextureListener = this }

    private fun finish(key: String?) {
        post { if (!closed && isAttachedToWindow) result(key) }
    }

    private fun decode(source: ImageReader) {
        source.acquireLatestImage()?.use { image ->
            val now = SystemClock.elapsedRealtime()
            if (closed || now - lastFrame < 240) return
            lastFrame = now
            val plane = image.planes[0]
            val buffer = plane.buffer
            if (pixels.size != buffer.remaining()) pixels = ByteArray(buffer.remaining())
            buffer.get(pixels)
            val luminance = PlanarYUVLuminanceSource(pixels, plane.rowStride, image.height,
                0, 0, image.width, image.height, false)
            try {
                val key = decoder.decode(BinaryBitmap(HybridBinarizer(luminance)), hints).text
                finish(key)
            } catch (_: ReaderException) {
                // A frame without a readable QR code is normal.
            } finally {
                decoder.reset()
            }
        }
    }

    @SuppressLint("MissingPermission") // MainActivity starts the scanner only after the permission grant.
    override fun onSurfaceTextureAvailable(texture: SurfaceTexture, width: Int, height: Int) {
        val manager = context.getSystemService(CameraManager::class.java)
        runCatching {
            val cameraId = manager.cameraIdList.firstOrNull {
                manager.getCameraCharacteristics(it).get(CameraCharacteristics.LENS_FACING) ==
                    CameraCharacteristics.LENS_FACING_BACK
            } ?: manager.cameraIdList.first()
            val formats = requireNotNull(manager.getCameraCharacteristics(cameraId)
                .get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP))
            val outputs = formats.getOutputSizes(SurfaceTexture::class.java).toSet()
            // A 4:3 stream gives a square code more room than a cropped video preview.
            size = formats.getOutputSizes(ImageFormat.YUV_420_888)
                .filter { it in outputs }.minBy { abs(it.width - 1280) + abs(it.height - 960) }
            texture.setDefaultBufferSize(size.width, size.height)
            fitPreview(width, height)
            preview = Surface(texture)
            reader = ImageReader.newInstance(size.width, size.height, ImageFormat.YUV_420_888, 2).apply {
                setOnImageAvailableListener({ if (!closed) decode(it) }, handler)
            }
            manager.openCamera(cameraId, object : CameraDevice.StateCallback() {
                override fun onOpened(device: CameraDevice) {
                    if (closed) return device.close()
                    camera = device
                    runCatching { start(device) }.onFailure { finish(null) }
                }
                override fun onDisconnected(device: CameraDevice) { device.close(); finish(null) }
                override fun onError(device: CameraDevice, error: Int) { device.close(); finish(null) }
            }, callbacks)
        }.onFailure { finish(null) }
    }

    @Suppress("DEPRECATION") // The session API accepting a Handler also works on Android 8.
    private fun start(device: CameraDevice) {
        val outputs = listOf(requireNotNull(preview), requireNotNull(reader).surface)
        val request = device.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW).apply {
            outputs.forEach { addTarget(it) }
            set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE)
        }.build()
        device.createCaptureSession(outputs, object : CameraCaptureSession.StateCallback() {
            override fun onConfigured(session: CameraCaptureSession) {
                if (closed) return session.close()
                this@InvitationScanner.session = session
                runCatching { session.setRepeatingRequest(request, null, handler) }.onFailure { finish(null) }
            }
            override fun onConfigureFailed(session: CameraCaptureSession) = finish(null)
        }, callbacks)
    }

    private fun fitPreview(width: Int, height: Int) {
        if (width == 0 || height == 0 || size.width == 0) return
        val rotation = display?.rotation ?: Surface.ROTATION_0
        val sideways = rotation == Surface.ROTATION_90 || rotation == Surface.ROTATION_270
        val w = if (sideways) size.width else size.height
        val h = if (sideways) size.height else size.width
        val scale = max(width.toFloat() / w, height.toFloat() / h)
        setTransform(Matrix().apply {
            if (sideways) {
                setScale(scale * w / height, scale * h / width, width / 2f, height / 2f)
                postRotate(-90f * rotation, width / 2f, height / 2f)
            } else {
                setScale(scale * w / width, scale * h / height, width / 2f, height / 2f)
                postRotate(-90f * rotation, width / 2f, height / 2f)
            }
        })
    }

    override fun onSurfaceTextureSizeChanged(texture: SurfaceTexture, width: Int, height: Int) = fitPreview(width, height)
    override fun onSurfaceTextureUpdated(texture: SurfaceTexture) = Unit
    override fun onSurfaceTextureDestroyed(texture: SurfaceTexture): Boolean {
        close()
        return true
    }

    fun close() {
        if (closed) return
        closed = true
        session?.close()
        camera?.close()
        preview?.release()
        handler.post {
            reader?.close()
            pixels.fill(0)
            worker.quitSafely()
        }
    }
}
