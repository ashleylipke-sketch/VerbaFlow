// Whether the signed-in person uses VerbaFlow with a personal account (on their own, not in an organisation).
// Set by App once /api/me has answered, before any page is shown.
let individual = false;
export const isIndividual = () => individual;
export function setIndividual(v: boolean) { individual = v; }

// The parts of VerbaFlow the person's plan includes (dictate, speech, meeting, meet, widget). Pages for the others are hidden.
export type Service = 'dictate' | 'speech' | 'meeting' | 'meet' | 'widget';
export const allServices: Service[] = ['dictate', 'speech', 'meeting', 'meet', 'widget'];
let services: string[] = allServices;
export const hasService = (s: Service) => services.includes(s);
export function setServices(v: string[] | undefined) { services = v ?? allServices; }
export const serviceName: Record<Service, string> = { dictate: 'Dictate', speech: 'Speech', meeting: 'Meeting recording', meet: 'Online meetings', widget: 'the Widget' };
/** The first list page the person's plan includes, for landing there. */
export const homePage = () => hasService('dictate') ? '#/dictate' : hasService('speech') ? '#/speech' : hasService('meeting') ? '#/' : hasService('widget') ? '#/widget' : '#/dictate';
