// $1 a month on the resource group: a tripwire, not a limit (budgets stop nothing and report 8 to 72 hours late).
param name string
param alertEmail string

@description('The first of a month.')
param startDate string

resource budget 'Microsoft.Consumption/budgets@2023-11-01' = {
  name: name
  properties: {
    category: 'Cost'
    amount: 1
    timeGrain: 'Monthly'
    timePeriod: {
      startDate: startDate
    }
    notifications: {
      // $0.01: something in this resource group is billing.
      actualOnePercent: {
        enabled: true
        operator: 'GreaterThanOrEqualTo'
        threshold: 1
        thresholdType: 'Actual'
        contactEmails: [alertEmail]
      }
      actualHundredPercent: {
        enabled: true
        operator: 'GreaterThanOrEqualTo'
        threshold: 100
        thresholdType: 'Actual'
        contactEmails: [alertEmail]
      }
    }
  }
}
