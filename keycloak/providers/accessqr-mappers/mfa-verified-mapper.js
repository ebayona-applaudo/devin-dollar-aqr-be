var completed = userSession.getNote("authenticators-completed");
var verified = false;
if (completed) {
  var executions = JSON.parse(completed);
  for (var id in executions) {
    var execution = realm.getAuthenticationExecutionById(id);
    if (!execution) {
      continue;
    }
    if (execution.getAuthenticator() === "auth-otp-form") {
      verified = true;
      break;
    }
    if (execution.getAuthenticator() === "auth-username-password-form") {
      var flow = realm.getAuthenticationFlowById(execution.getParentFlow());
      if (!flow || flow.getAlias() !== "accessqr local forms") {
        continue;
      }
      // Required OTP either succeeds in the flow or schedules CONFIGURE_TOTP before token issuance.
      var siblings = realm.getAuthenticationExecutionsStream(flow.getId()).iterator();
      while (siblings.hasNext()) {
        var sibling = siblings.next();
        if (sibling.isRequired() && sibling.getAuthenticator() === "auth-otp-form") {
          verified = true;
          break;
        }
      }
    }
  }
}
verified ? true : null;
