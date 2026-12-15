# The two disposable containers share no process state. Only Rails writes records
# and stores the uploaded file. The verification phase never seeds or migrates.
require 'digest'
require 'stringio'
require './config/environment'

phase = ARGV.fetch(0)
marker = Digest::SHA256.hexdigest(ENV.delete('LAB_TOKEN'))
payload = "CUSTOS Redmine attachment\n#{marker}\n".b
subject = "Recovery #{marker}"
identifier = 'custos-recovery'
filename = 'evidence.txt'
folder = '/work/site/files'

raise 'Unexpected Rails environment' unless Rails.env.production?
raise 'Unexpected attachment root' unless Attachment.storage_path == folder
db = ActiveRecord::Base.connection_db_config
raise 'Unexpected DB' unless db.adapter == 'mysql2' && db.database == 'custoslab'
version = ActiveRecord::Base.connection.select_value('SELECT VERSION()')
raise 'Expected MariaDB 10.11' unless version.match?(/\A10\.11\..*MariaDB/i)
# Resolve the singleton before creating an issue can enqueue mailer jobs. A
# second thread entering User.anonymous concurrently could race the first one.
User.anonymous if phase == 'seed' && !AnonymousUser.unscoped.exists?
guest = AnonymousUser.unscoped.sole
raise 'Expected a guest' if guest.logged? || guest.admin?
admin = User.find_by!(login: 'admin')
User.current = admin
if phase == 'seed'
  # Seed exactly the reference records this issue needs. The default-data rake
  # task catches loader errors and can exit successfully with no trackers.
  status = IssueStatus.create!(name: 'Open', is_closed: false, position: 1)
  tracker = Tracker.create!(name: 'Support', default_status_id: status.id, position: 1)
  priority = IssuePriority.create!(name: 'Normal', position: 1, is_default: true)
  project = Project.create!(name: 'CUSTOS recovery', identifier: identifier, is_public: false,
                            enabled_module_names: ['issue_tracking'], tracker_ids: [tracker.id])
  issue = Issue.create!(project: project, tracker: tracker, author: admin, status: tracker.default_status,
                        priority: priority, subject: subject, description: marker)
  Attachment.create!(container: issue, author: admin, filename: filename,
                     content_type: 'text/plain', file: StringIO.new(payload))
end

project = Project.find_by!(identifier: identifier)
raise 'Unexpected project access' if project.is_public? || project.visible?(guest)
raise 'Issue tracking disabled' unless project.module_enabled?(:issue_tracking)
issue = project.issues.sole
raise 'Unexpected issue' unless issue.subject == subject && issue.description == marker && issue.author == admin
raise 'Issue reference data mismatch' unless issue.tracker.name == 'Support' &&
  issue.status.name == 'Open' && issue.priority.name == 'Normal'
raise 'Unexpected issue visibility' unless issue.visible?(admin) && !issue.visible?(guest)
attachment = issue.attachments.sole
raise 'Unexpected attachment' unless attachment.filename == filename && attachment.author == admin
raise 'Attachment size mismatch' unless attachment.filesize == payload.bytesize
path = File.realpath(attachment.diskfile)
raise 'Unexpected file location' unless path.start_with?(folder + '/') && path == attachment.diskfile
expected = Digest::SHA256.hexdigest(payload)
raise 'Attachment digest mismatch' unless attachment.digest == expected && Digest::SHA256.file(path).hexdigest == expected
puts "Redmine #{phase} OK · private project, issue, author, guest restrictions, attachment SHA-256"
