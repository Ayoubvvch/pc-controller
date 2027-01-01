package com.remote.pccontroller

import android.content.Context
import android.graphics.*
import android.os.SystemClock
import android.util.AttributeSet
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import android.view.View
import kotlin.math.abs
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.min

class ScreenControlView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : View(context, attrs) {

    var onTargetChanged: ((normX: Float, normY: Float, pixelX: Int, pixelY: Int) -> Unit)? = null
    var onDirectTap: ((normX: Float, normY: Float) -> Unit)? = null
    var directTapEnabled: Boolean = false
        set(value) {
            field = value
            invalidate()
        }

    private var bitmap: Bitmap? = null
    private var virtualWidth: Int = 0
    private var virtualHeight: Int = 0
    private val imageMatrix = Matrix()
    private val inverseMatrix = Matrix()
    private var minScale = 1f
    private var maxScale = 6f

    private var targetNormX = 0.5f
    private var targetNormY = 0.5f
    private var hasTarget = false

    private var pcCursorNormX = -1f
    private var pcCursorNormY = -1f

    private var isAiming = false
    private var fingerScreenX = 0f
    private var fingerScreenY = 0f
    private var hadMultiTouch = false

    private var lastPanX = 0f
    private var lastPanY = 0f

    // Short rolling history to filter capacitive thumb roll-off jitter on ACTION_UP
    private data class TouchSample(val timeMs: Long, val x: Float, val y: Float)
    private val touchHistory = ArrayDeque<TouchSample>(8)

    // Brief ripple flash animation confirming exact clicked pixel on release
    private var clickFlashNormX = -1f
    private var clickFlashNormY = -1f
    private var clickFlashStartMs = 0L
    private val clickFlashDurationMs = 280L

    private val density = resources.displayMetrics.density

    private val bmpPaint = Paint(Paint.ANTI_ALIAS_FLAG or Paint.FILTER_BITMAP_FLAG)
    private val targetRingPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#38BDF8")
        style = Paint.Style.STROKE
        strokeWidth = 2.5f * density
    }
    private val targetOuterShadowPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.argb(180, 0, 0, 0)
        style = Paint.Style.STROKE
        strokeWidth = 4.5f * density
    }
    private val targetCrossPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#F43F5E")
        style = Paint.Style.STROKE
        strokeWidth = 1.8f * density
    }
    private val targetDotPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#F43F5E")
        style = Paint.Style.FILL
    }
    private val clickFlashPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#10B981")
        style = Paint.Style.STROKE
        strokeWidth = 3f * density
    }
    private val clickFlashFillPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#10B981")
        style = Paint.Style.FILL
    }
    private val pcCursorPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#F59E0B")
        style = Paint.Style.STROKE
        strokeWidth = 2f * density
    }
    private val loupeBorderPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#38BDF8")
        style = Paint.Style.STROKE
        strokeWidth = 3f * density
    }
    private val loupeBorderDirectPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#10B981")
        style = Paint.Style.STROKE
        strokeWidth = 3.2f * density
    }
    private val loupeShadowPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.argb(170, 0, 0, 0)
        style = Paint.Style.FILL
    }
    private val loupeBgPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#0B0F19")
        style = Paint.Style.FILL
    }
    private val badgeBgPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.argb(225, 15, 23, 42)
        style = Paint.Style.FILL
    }
    private val badgeTextPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.WHITE
        textSize = 11f * density
        typeface = Typeface.create(Typeface.MONOSPACE, Typeface.BOLD)
        textAlign = Paint.Align.CENTER
    }

    private val scaleDetector = ScaleGestureDetector(context, object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
        override fun onScale(detector: ScaleGestureDetector): Boolean {
            val bmp = bitmap ?: return false
            val curScale = getCurrentScale()
            val factor = detector.scaleFactor
            val targetScale = (curScale * factor).coerceIn(minScale, maxScale)
            val actualFactor = targetScale / curScale
            imageMatrix.postScale(actualFactor, actualFactor, detector.focusX, detector.focusY)
            constrainMatrix(bmp)
            invalidate()
            return true
        }
    })

    fun setScreenBitmap(
        newBmp: Bitmap,
        cursorNormX: Float = -1f,
        cursorNormY: Float = -1f,
        keepZoom: Boolean = true,
        physicalWidth: Int = 0,
        physicalHeight: Int = 0
    ) {
        val oldBmp = bitmap
        bitmap = newBmp
        pcCursorNormX = cursorNormX
        pcCursorNormY = cursorNormY
        if (physicalWidth > 0 && physicalHeight > 0) {
            virtualWidth = physicalWidth
            virtualHeight = physicalHeight
        }

        val sameSize = oldBmp != null && oldBmp.width == newBmp.width && oldBmp.height == newBmp.height
        val shouldNotify = !hasTarget || !sameSize || oldBmp == null
        if (!keepZoom || !sameSize || oldBmp == null) {
            fitBitmapToView()
        }
        if (!hasTarget) {
            targetNormX = if (cursorNormX in 0f..1f) cursorNormX else 0.5f
            targetNormY = if (cursorNormY in 0f..1f) cursorNormY else 0.5f
            hasTarget = true
        }
        if (shouldNotify) {
            notifyTarget()
        }
        invalidate()
    }

    fun triggerClickFlash(normX: Float = targetNormX, normY: Float = targetNormY) {
        clickFlashNormX = normX.coerceIn(0f, 1f)
        clickFlashNormY = normY.coerceIn(0f, 1f)
        clickFlashStartMs = SystemClock.uptimeMillis()
        postInvalidateOnAnimation()
    }

    fun resetZoom() {
        fitBitmapToView()
        invalidate()
    }

    fun getTargetNorm(): Pair<Float, Float> = Pair(targetNormX, targetNormY)

    fun getTargetPhysicalPixels(): Pair<Int, Int> {
        val bmp = bitmap ?: return Pair(0, 0)
        val w = if (virtualWidth > 0) virtualWidth else bmp.width
        val h = if (virtualHeight > 0) virtualHeight else bmp.height
        val px = (targetNormX * max(1, w - 1)).toInt()
        val py = (targetNormY * max(1, h - 1)).toInt()
        return Pair(px, py)
    }

    fun nudgeTargetPixels(dxPx: Int, dyPx: Int) {
        val bmp = bitmap ?: return
        val w = (if (virtualWidth > 0) virtualWidth else bmp.width).toFloat()
        val h = (if (virtualHeight > 0) virtualHeight else bmp.height).toFloat()
        val curPxX = (targetNormX * w) + dxPx
        val curPxY = (targetNormY * h) + dyPx
        targetNormX = (curPxX / max(1f, w)).coerceIn(0f, 1f)
        targetNormY = (curPxY / max(1f, h)).coerceIn(0f, 1f)
        hasTarget = true
        notifyTarget()
        invalidate()
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        if (bitmap != null) {
            fitBitmapToView()
        }
    }

    private fun fitBitmapToView() {
        val bmp = bitmap ?: return
        if (width <= 0 || height <= 0) return
        val scaleX = width.toFloat() / bmp.width.toFloat()
        val scaleY = height.toFloat() / bmp.height.toFloat()
        minScale = min(scaleX, scaleY)
        maxScale = max(minScale * 7f, 4f)
        val dx = (width - bmp.width * minScale) / 2f
        val dy = (height - bmp.height * minScale) / 2f
        imageMatrix.reset()
        imageMatrix.postScale(minScale, minScale)
        imageMatrix.postTranslate(dx, dy)
    }

    private fun getCurrentScale(): Float {
        val vals = FloatArray(9)
        imageMatrix.getValues(vals)
        return vals[Matrix.MSCALE_X]
    }

    private fun constrainMatrix(bmp: Bitmap) {
        val rect = RectF(0f, 0f, bmp.width.toFloat(), bmp.height.toFloat())
        imageMatrix.mapRect(rect)
        var dx = 0f
        var dy = 0f
        if (rect.width() <= width) {
            dx = width / 2f - rect.centerX()
        } else {
            if (rect.left > 0) dx = -rect.left
            if (rect.right < width) dx = width - rect.right
        }
        if (rect.height() <= height) {
            dy = height / 2f - rect.centerY()
        } else {
            if (rect.top > 0) dy = -rect.top
            if (rect.bottom < height) dy = height - rect.bottom
        }
        imageMatrix.postTranslate(dx, dy)
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        val bmp = bitmap ?: return false
        scaleDetector.onTouchEvent(event)

        val nowMs = SystemClock.uptimeMillis()
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                fingerScreenX = event.x
                fingerScreenY = event.y
                hadMultiTouch = false
                isAiming = true
                touchHistory.clear()
                recordTouchSample(nowMs, event.x, event.y)
                updateTargetFromScreenPoint(event.x, event.y, bmp)
                invalidate()
                return true
            }
            MotionEvent.ACTION_POINTER_DOWN -> {
                hadMultiTouch = true
                isAiming = false
                touchHistory.clear()
                lastPanX = getMidX(event)
                lastPanY = getMidY(event)
                invalidate()
                return true
            }
            MotionEvent.ACTION_MOVE -> {
                if (event.pointerCount >= 2 || hadMultiTouch) {
                    if (event.pointerCount >= 2) {
                        val midX = getMidX(event)
                        val midY = getMidY(event)
                        if (!scaleDetector.isInProgress) {
                            imageMatrix.postTranslate(midX - lastPanX, midY - lastPanY)
                            constrainMatrix(bmp)
                        }
                        lastPanX = midX
                        lastPanY = midY
                        invalidate()
                    }
                    return true
                }

                fingerScreenX = event.x
                fingerScreenY = event.y
                isAiming = true
                recordTouchSample(nowMs, event.x, event.y)
                updateTargetFromScreenPoint(event.x, event.y, bmp)
                invalidate()
                return true
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                val wasAiming = isAiming
                isAiming = false
                if (!hadMultiTouch && wasAiming && event.actionMasked == MotionEvent.ACTION_UP) {
                    val (stableX, stableY) = resolveLiftPoint(nowMs, event.x, event.y)
                    updateTargetFromScreenPoint(stableX, stableY, bmp)
                    // Direct Tap fires strictly on finger RELEASE so user can aim with loupe first.
                    // Placing a 2nd finger cancels aiming (pinch/pan).
                    if (directTapEnabled) {
                        triggerClickFlash(targetNormX, targetNormY)
                        onDirectTap?.invoke(targetNormX, targetNormY)
                    }
                }
                touchHistory.clear()
                invalidate()
                return true
            }
        }
        return super.onTouchEvent(event)
    }

    private fun recordTouchSample(timeMs: Long, x: Float, y: Float) {
        touchHistory.addLast(TouchSample(timeMs, x, y))
        while (touchHistory.size > 6) {
            touchHistory.removeFirst()
        }
    }

    private fun resolveLiftPoint(upTimeMs: Long, upX: Float, upY: Float): Pair<Float, Float> {
        val last = touchHistory.lastOrNull() ?: return Pair(upX, upY)
        val dt = upTimeMs - last.timeMs
        val jump = hypot((upX - last.x).toDouble(), (upY - last.y).toDouble()).toFloat()
        // If thumb rolled slightly during lift (< 40ms, sudden 2.5..16dp jump), keep the aimed point
        if (dt in 0..40 && jump > 2.5f * density && jump < 16f * density) {
            return Pair(last.x, last.y)
        }
        return Pair(upX, upY)
    }

    private fun getMidX(e: MotionEvent): Float =
        if (e.pointerCount >= 2) (e.getX(0) + e.getX(1)) / 2f else e.x

    private fun getMidY(e: MotionEvent): Float =
        if (e.pointerCount >= 2) (e.getY(0) + e.getY(1)) / 2f else e.y

    private fun updateTargetFromScreenPoint(sx: Float, sy: Float, bmp: Bitmap) {
        imageMatrix.invert(inverseMatrix)
        val pts = floatArrayOf(sx, sy)
        inverseMatrix.mapPoints(pts)
        targetNormX = (pts[0] / bmp.width.toFloat()).coerceIn(0f, 1f)
        targetNormY = (pts[1] / bmp.height.toFloat()).coerceIn(0f, 1f)
        hasTarget = true
        notifyTarget()
    }

    private fun notifyTarget() {
        val (px, py) = getTargetPhysicalPixels()
        onTargetChanged?.invoke(targetNormX, targetNormY, px, py)
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val bmp = bitmap ?: return

        canvas.drawBitmap(bmp, imageMatrix, bmpPaint)

        // Draw subtle amber marker for current PC cursor position
        if (pcCursorNormX in 0f..1f && pcCursorNormY in 0f..1f) {
            val curPts = floatArrayOf(pcCursorNormX * bmp.width, pcCursorNormY * bmp.height)
            imageMatrix.mapPoints(curPts)
            canvas.drawCircle(curPts[0], curPts[1], 7f * density, pcCursorPaint)
        }

        // Draw expanding emerald click-flash ripple when a click is fired
        if (clickFlashStartMs > 0L) {
            val elapsed = SystemClock.uptimeMillis() - clickFlashStartMs
            if (elapsed < clickFlashDurationMs) {
                val p = (elapsed.toFloat() / clickFlashDurationMs.toFloat()).coerceIn(0f, 1f)
                val eased = 1f - (1f - p) * (1f - p)
                val pts = floatArrayOf(clickFlashNormX * bmp.width, clickFlashNormY * bmp.height)
                imageMatrix.mapPoints(pts)
                val alpha = ((1f - p) * 235f).toInt().coerceIn(0, 255)
                val r = (8f + 34f * eased) * density
                clickFlashPaint.alpha = alpha
                clickFlashFillPaint.alpha = (alpha * 0.25f).toInt()
                canvas.drawCircle(pts[0], pts[1], r, clickFlashFillPaint)
                canvas.drawCircle(pts[0], pts[1], r, clickFlashPaint)
                postInvalidateOnAnimation()
            } else {
                clickFlashStartMs = 0L
            }
        }

        // Draw locked precision crosshair target
        if (hasTarget) {
            val pts = floatArrayOf(targetNormX * bmp.width, targetNormY * bmp.height)
            imageMatrix.mapPoints(pts)
            val tx = pts[0]
            val ty = pts[1]
            val r = 16f * density
            val gap = 5f * density

            canvas.drawCircle(tx, ty, r, targetOuterShadowPaint)
            canvas.drawCircle(tx, ty, r, if (directTapEnabled && isAiming) loupeBorderDirectPaint else targetRingPaint)
            canvas.drawLine(tx - r - 6f * density, ty, tx - gap, ty, targetCrossPaint)
            canvas.drawLine(tx + gap, ty, tx + r + 6f * density, ty, targetCrossPaint)
            canvas.drawLine(tx, ty - r - 6f * density, tx, ty - gap, targetCrossPaint)
            canvas.drawLine(tx, ty + gap, tx, ty + r + 6f * density, targetCrossPaint)
            canvas.drawCircle(tx, ty, 3f * density, targetDotPaint)
        }

        // Draw floating 2.6x precision Magnifier Loupe while dragging finger
        if (isAiming) {
            drawMagnifierLoupe(canvas, bmp)
        }
    }

    private fun drawMagnifierLoupe(canvas: Canvas, bmp: Bitmap) {
        val loupeRadius = 68f * density
        val offsetUp = 104f * density

        val cx = fingerScreenX.coerceIn(loupeRadius + 10f * density, width - loupeRadius - 10f * density)
        val cy = if (fingerScreenY - offsetUp - loupeRadius > 12f * density) {
            fingerScreenY - offsetUp
        } else {
            (fingerScreenY + offsetUp).coerceAtMost(height - loupeRadius - 12f * density)
        }

        val targetPxX = targetNormX * bmp.width
        val targetPxY = targetNormY * bmp.height
        val zoomRatio = 2.6f * getCurrentScale()
        val sampleHalfW = loupeRadius / zoomRatio

        val srcRect = Rect(
            (targetPxX - sampleHalfW).toInt(),
            (targetPxY - sampleHalfW).toInt(),
            (targetPxX + sampleHalfW).toInt(),
            (targetPxY + sampleHalfW).toInt()
        )
        val dstRect = RectF(cx - loupeRadius, cy - loupeRadius, cx + loupeRadius, cy + loupeRadius)

        // Outer shadow
        canvas.drawCircle(cx, cy + 3f * density, loupeRadius + 5f * density, loupeShadowPaint)

        // Clip circle & draw zoomed pixels
        val saveCount = canvas.save()
        val clipPath = Path().apply { addCircle(cx, cy, loupeRadius, Path.Direction.CW) }
        canvas.clipPath(clipPath)
        canvas.drawCircle(cx, cy, loupeRadius, loupeBgPaint)

        // Clamp srcRect safely inside bitmap bounds while keeping target centered
        val clampedLeft = max(0, srcRect.left)
        val clampedTop = max(0, srcRect.top)
        val clampedRight = min(bmp.width, srcRect.right)
        val clampedBottom = min(bmp.height, srcRect.bottom)
        if (clampedRight > clampedLeft && clampedBottom > clampedTop) {
            val scaleX = dstRect.width() / max(1, srcRect.width()).toFloat()
            val scaleY = dstRect.height() / max(1, srcRect.height()).toFloat()
            val mappedDst = RectF(
                dstRect.left + (clampedLeft - srcRect.left) * scaleX,
                dstRect.top + (clampedTop - srcRect.top) * scaleY,
                dstRect.left + (clampedRight - srcRect.left) * scaleX,
                dstRect.top + (clampedBottom - srcRect.top) * scaleY
            )
            canvas.drawBitmap(bmp, Rect(clampedLeft, clampedTop, clampedRight, clampedBottom), mappedDst, bmpPaint)
        }

        // Sharp center crosshair inside loupe
        val cr = 18f * density
        canvas.drawLine(cx - cr, cy, cx + cr, cy, targetCrossPaint)
        canvas.drawLine(cx, cy - cr, cx, cy + cr, targetCrossPaint)
        canvas.drawCircle(cx, cy, 2.5f * density, targetDotPaint)
        canvas.restoreToCount(saveCount)

        // Loupe glowing ring (emerald when release-to-click Direct Tap is armed)
        canvas.drawCircle(cx, cy, loupeRadius, if (directTapEnabled) loupeBorderDirectPaint else loupeBorderPaint)

        // Live pixel readout badge below loupe
        val (px, py) = getTargetPhysicalPixels()
        val label = if (directTapEnabled) "$px, $py • Release = Click" else "$px, $py"
        val badgeW = max(96f * density, badgeTextPaint.measureText(label) + 22f * density)
        val badgeH = 22f * density
        val badgeTop = min(height - badgeH - 4f * density, cy + loupeRadius + 6f * density)
        val badgeLeft = (cx - badgeW / 2f).coerceIn(6f * density, max(6f * density, width - badgeW - 6f * density))
        val badgeRect = RectF(badgeLeft, badgeTop, badgeLeft + badgeW, badgeTop + badgeH)
        canvas.drawRoundRect(badgeRect, 11f * density, 11f * density, badgeBgPaint)
        canvas.drawText(label, badgeRect.centerX(), badgeTop + 15f * density, badgeTextPaint)
    }
}
