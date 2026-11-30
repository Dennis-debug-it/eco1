import { Link } from 'react-router-dom'
import { PageHead } from '../../components/ui'
import { EmailTemplateEditor } from '../../components/EmailTemplateEditor'

export default function EmailTemplatesPage() {
  return (
    <>
      <PageHead title="Email templates" sub={<>The wording of every message Ecosys Payroll sends. Emails go out in the letterhead from the <Link to="/operator/documents">Document designer</Link>, with a plain-text copy alongside.
        Quotation and letter emails are worded there too; candidate emails under each organisation's Recruitment.</>} />
      <EmailTemplateEditor baseUrl="/api/platform/email-templates" mode="ecosys" />
    </>
  )
}
