import { isIndividual, serviceName, type Service } from './whoami';

/** Shown instead of a page whose part of VerbaFlow the person's plan does not include. */
export default function NotInPlan({ service }: { service: Service }) {
  return <div className="card">
    <h2>Not in your plan</h2>
    <p>{isIndividual()
      ? <>Your plan does not include {serviceName[service]}. You can choose a plan that does on <a href="#/plan">Your plan</a>.</>
      : <>Your organisation’s plan does not include {serviceName[service]}. An administrator can ask VerbaFlow to add it.</>}</p>
    <p className="note">Recordings you made before stay open: find them with Search.</p>
  </div>;
}
