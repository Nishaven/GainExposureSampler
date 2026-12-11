// ============================================================
// 文件：ZoomPictureBox.cs
// 模块：UI（图片缩放预览控件）
// 说明：支持滚轮缩放（以鼠标为锚点）、左键拖拽平移、恢复（适应窗口居中）的图片预览控件。
//       用于 VIDI 识别窗口「表0」的图片预览区。
// ============================================================
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace GainExposureSampler.UI
{
    /// <summary>可缩放、可拖拽平移、可恢复的图片预览控件</summary>
    public class ZoomPictureBox : Control
    {
        Bitmap m_image;
        float m_zoom = 1f;
        PointF m_pan = PointF.Empty;
        bool m_dragging;
        Point m_last;

        public ZoomPictureBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(34, 38, 44);
        }

        /// <summary>设置显示图片（会释放旧图并恢复到适应窗口）</summary>
        public Bitmap Image
        {
            get { return m_image; }
            set
            {
                Bitmap old = m_image;
                m_image = value;
                if (old != null) old.Dispose();
                FitToView();
                Invalidate();
            }
        }

        /// <summary>恢复：图片适应窗口并居中</summary>
        public void ResetView()
        {
            FitToView();
            Invalidate();
        }

        void FitToView()
        {
            if (m_image == null || ClientSize.Width <= 0 || ClientSize.Height <= 0)
            {
                m_zoom = 1f;
                m_pan = PointF.Empty;
                return;
            }
            float zx = (float)ClientSize.Width / m_image.Width;
            float zy = (float)ClientSize.Height / m_image.Height;
            m_zoom = Math.Min(zx, zy);
            if (m_zoom <= 0f || float.IsNaN(m_zoom) || float.IsInfinity(m_zoom)) m_zoom = 1f;
            m_pan = PointF.Empty;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            if (m_image == null) return;
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float w = m_image.Width * m_zoom;
            float h = m_image.Height * m_zoom;
            float x = (ClientSize.Width - w) / 2f + m_pan.X;
            float y = (ClientSize.Height - h) / 2f + m_pan.Y;
            e.Graphics.DrawImage(m_image, x, y, w, h);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (m_image == null) return;

            float oldZoom = m_zoom;
            float factor = e.Delta > 0 ? 1.15f : 1f / 1.15f;
            float nz = Math.Max(0.02f, Math.Min(40f, m_zoom * factor));

            // 以鼠标位置为锚点缩放：保持鼠标下的图像点不动
            float wOld = m_image.Width * oldZoom, hOld = m_image.Height * oldZoom;
            float wNew = m_image.Width * nz, hNew = m_image.Height * nz;
            float fx = (e.X - ((ClientSize.Width - wOld) / 2f + m_pan.X)) / wOld;
            float fy = (e.Y - ((ClientSize.Height - hOld) / 2f + m_pan.Y)) / hOld;
            m_zoom = nz;
            m_pan = new PointF(
                e.X - (ClientSize.Width - wNew) / 2f - fx * wNew,
                e.Y - (ClientSize.Height - hNew) / 2f - fy * hNew);
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && m_image != null)
            {
                m_dragging = true;
                m_last = e.Location;
                Cursor = Cursors.Hand;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (m_dragging)
            {
                m_pan = new PointF(m_pan.X + (e.X - m_last.X), m_pan.Y + (e.Y - m_last.Y));
                m_last = e.Location;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left)
            {
                m_dragging = false;
                Cursor = Cursors.Default;
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Invalidate();
        }
    }
}
