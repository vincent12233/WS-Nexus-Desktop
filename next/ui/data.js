import photo0 from './portraits/1580489944761-15a19d654956.jpg'
import photo1 from './portraits/1500648767791-00dcc994a43e.jpg'
import photo2 from './portraits/1531123897727-8f129e1688ce.jpg'
import photo3 from './portraits/1522075469751-3a6694fb2f61.jpg'
import photo4 from './portraits/1524504388940-b1c1722653e1.jpg'
import photo5 from './portraits/1535713875002-d1d0cf377fde.jpg'
import photo6 from './portraits/1506794778202-cad84cf45f1d.jpg'
import photo7 from './portraits/1534528741775-53994a69daeb.jpg'

export const localPhoto = photo7
export const boxNames={assistant:'助理私聊',support:'客服群聊',vip:'VIP 群聊',third:'三方私聊'}
export const generalModes=['运营分析','自动化管理','通用问答','代码']
export const privateModes=['翻译','会话摘要','回复建议','资料提取']
export const moduleTone=key=>['groups','customers','assistant','enrich','governance'].includes(key)?'plum':
  ['phone','review','tasks','business','automation'].includes(key)?'coral':undefined

const portraits = [photo0, photo1, photo2, photo3, photo4, photo5, photo6]
export const avatarUrl = index => portraits[index] || null
