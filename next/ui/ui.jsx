// shadcn/ui registry components adapted to Preact and local CSS. See third-party.txt.
import { ChevronDown } from './icons.js'

export function NativeSelect({size = 'default', ...props}) {
  return <div data-slot="native-select-wrapper">
    <select data-slot="native-select" data-size={size} {...props}/>
    <ChevronDown data-slot="native-select-icon"/>
  </div>
}

export const NativeSelectOption = props => <option data-slot="native-select-option" {...props}/>
export const Kbd = props => <kbd data-slot="kbd" {...props}/>
export const Badge = ({variant = 'default', ...props}) =>
  <span data-slot="badge" data-variant={variant} {...props}/>

export function Table(props) {
  return <div data-slot="table-container"><table data-slot="table" {...props}/></div>
}

export const TableHeader = props => <thead data-slot="table-header" {...props}/>
export const TableBody = props => <tbody data-slot="table-body" {...props}/>
export const TableRow = props => <tr data-slot="table-row" {...props}/>
export const TableHead = props => <th data-slot="table-head" scope="col" {...props}/>
export const TableCell = props => <td data-slot="table-cell" {...props}/>
