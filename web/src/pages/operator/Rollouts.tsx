import { PageHead } from '../../components/ui'
import { FeatureRollouts } from './FeatureRollouts'

export default function RolloutsPage() {
  return (
    <>
      <PageHead title="Feature rollouts" sub="Changes being switched on gradually: a share of organisations, named pilots, and an instant rollback." />
      <FeatureRollouts />
    </>
  )
}
