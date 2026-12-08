using System;
using System.Drawing;
using System.Windows.Forms;

namespace WorkBuddyLauncher
{
    /// JDK-style wizard frame: gradient banner on top, white content area, and a Back/Next/Cancel
    /// bar at the bottom. Subclasses add Panel pages to the content area and switch them with ShowPage.
    internal abstract class WizardForm : Form
    {
        private readonly Panel _content = new Panel();
        private readonly Panel _footer = new Panel();
        protected readonly BannerPanel Banner;
        protected Button BackButton = new Button();
        protected Button NextButton = new Button();
        protected Button BtnCancel = new Button();

        protected int ContentWidth
        {
            get { return _content.ClientSize.Width; }
        }

        protected WizardForm(string bannerTitle, string bannerSubtitle)
        {
            Text = bannerTitle;
            Icon = AppIcon.Value;
            Font = SystemFonts.MessageBoxFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(504, 400);
            BackColor = Color.White;

            _content.Dock = DockStyle.Fill;
            _content.BackColor = Color.White;
            Controls.Add(_content);

            _footer.Dock = DockStyle.Bottom;
            _footer.Height = 48;
            _footer.BackColor = SystemColors.Control;
            _footer.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (var pen = new Pen(Color.FromArgb(210, 214, 219)))
                {
                    e.Graphics.DrawLine(pen, 0, 0, _footer.Width, 0);
                }
            };
            Controls.Add(_footer);

            BackButton.Text = "< Back(&B)";
            BackButton.SetBounds(250, 10, 88, 27);
            BackButton.Click += delegate { OnBack(); };
            _footer.Controls.Add(BackButton);

            NextButton.Text = "Next(&N) >";
            NextButton.SetBounds(346, 10, 88, 27);
            NextButton.Click += delegate { OnNext(); };
            _footer.Controls.Add(NextButton);

            BtnCancel.Text = "Cancel";
            BtnCancel.SetBounds(442, 10, 56, 27);
            BtnCancel.Click += delegate { OnCancel(); };
            _footer.Controls.Add(BtnCancel);

            Banner = new BannerPanel(bannerTitle, bannerSubtitle, 92);
            Controls.Add(Banner);

            AcceptButton = NextButton;
            CancelButton = BtnCancel;
        }

        /// Cancel: setting DialogResult does not close the window under Application.Run; Close() is required.
        protected virtual void OnCancel()
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }

        protected Panel MakePage()
        {
            var page = new Panel();
            page.Location = new Point(0, 0);
            page.Size = _content.ClientSize;
            page.BackColor = Color.White;
            page.Visible = false;
            _content.Controls.Add(page);
            return page;
        }

        protected void ShowPage(Control page)
        {
            foreach (Control child in _content.Controls)
            {
                child.Visible = child == page;
            }
        }

        protected Label MakePageTitle(Control page, string text, int y)
        {
            var label = new Label();
            label.Font = new Font(Font.FontFamily, 11.5f, FontStyle.Bold);
            label.SetBounds(28, y, ContentWidth - 56, 30);
            label.Text = text;
            page.Controls.Add(label);
            return label;
        }

        protected Label MakePageText(Control page, string text, int y, int height)
        {
            var label = new Label();
            label.SetBounds(28, y, ContentWidth - 56, height);
            label.Text = text;
            page.Controls.Add(label);
            return label;
        }

        protected abstract void OnBack();

        protected abstract void OnNext();
    }
}
