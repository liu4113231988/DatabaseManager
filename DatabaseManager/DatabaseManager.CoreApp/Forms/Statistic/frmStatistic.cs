using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using DatabaseManager.Core;
using DatabaseManager.Core.Model;
using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace DatabaseManager.Forms
{
    public partial class frmStatistic : Form
    {
        private DatabaseType databaseType { get; set; }
        private ConnectionInfo connectionInfo { get; set; }
        private string schema;
        private DbStatistic statistic;
        private bool isBusy = false;

        public frmStatistic(DatabaseType databaseType, ConnectionInfo connectionInfo, string schema)
        {
            InitializeComponent();

            this.databaseType = databaseType;
            this.connectionInfo = connectionInfo;
            this.schema = schema;

            this.statistic = new DbStatistic(this.databaseType, this.connectionInfo);
        }

        public void Subscribe(IObserver<FeedbackInfo> observer)
        {
            this.statistic.Subscribe(observer);
        }

        private async void btnStart_Click(object sender, EventArgs e)
        {
            this.isBusy = true;
            this.btnStart.Enabled = false;

            try
            {
                if (this.rbTableRowCount.Checked)
                {
                    IEnumerable<TableRecordCount> records = await this.statistic.CountTableRecords();

                    frmTableRecordCount form = new frmTableRecordCount();

                    form.LoadData(records);

                    form.ShowDialog();
                }
                else if(this.rbColumnContentLength.Checked)
                {
                    IEnumerable<TableColumnContentMaxLength> records = await this.statistic.GetTableColumnContentLengths();

                    frmTableColumnContentMaxLength form = new frmTableColumnContentMaxLength();

                    form.LoadData(records);

                    form.ShowDialog();
                }
                else
                {
                    MessageBox.Show("Please select an item.");
                }
            }
            catch (Exception ex)
            {
                string errMsg = ExceptionHelper.GetExceptionDetails(ex);

                LogHelper.LogError(errMsg);

                MessageBox.Show(errMsg);               
            }
            finally
            {
                this.isBusy = false;
                this.btnStart.Enabled = true;
            }
        }

        private void btnClose_Click(object sender, EventArgs e)
        {
            if (this.isBusy)
            {
                MessageBox.Show("The statistic is still running. Please wait until it is completed.", "Information", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            this.Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (this.isBusy)
            {
                MessageBox.Show("The statistic is still running. Please wait until it is completed.", "Information", MessageBoxButtons.OK, MessageBoxIcon.Information);
                e.Cancel = true;
            }

            base.OnFormClosing(e);
        }
    }
}
