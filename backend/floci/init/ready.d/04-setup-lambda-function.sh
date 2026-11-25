#!/bin/sh
set -eu

. "$(dirname "$0")/resources.env"
# Optional, gitignored: AWS_BEARER_TOKEN_BEDROCK for real Bedrock. Without it the Lambda uses Floci's stub.
if [ -f "$(dirname "$0")/local.env" ]; then
  . "$(dirname "$0")/local.env"
fi

ZIP=/etc/floci/artifacts/functions.zip

if [ ! -f "$ZIP" ]; then
  # A failed hook shuts Floci down, so skip instead: uploads still work without the Lambda.
  echo "Skipping Lambda setup: $ZIP is missing. From backend/, run: dotnet lambda package --project-location src/Functions/Screenshots -o floci/artifacts/functions.zip" >&2
  exit 0
fi

if aws lambda get-function --function-name "$FUNCTION" >/dev/null 2>&1; then
  aws lambda update-function-code --function-name "$FUNCTION" --zip-file "fileb://$ZIP"
else
  ACCOUNT=$(aws sts get-caller-identity --query Account --output text)
  if [ -n "${AWS_BEARER_TOKEN_BEDROCK:-}" ]; then
    # Real Bedrock: only the Bedrock client leaves Floci; S3 stays on AWS_ENDPOINT_URL.
    BEDROCK_VARS="\"BEDROCK_MODEL_ID\":\"$BEDROCK_MODEL_ID\",\"AWS_ENDPOINT_URL_BEDROCK_RUNTIME\":\"$BEDROCK_ENDPOINT_URL\",\"AWS_BEARER_TOKEN_BEDROCK\":\"$AWS_BEARER_TOKEN_BEDROCK\""
  else
    BEDROCK_VARS="\"BEDROCK_MODEL_ID\":\"$BEDROCK_MODEL_ID\""
  fi
  # JSON, not shorthand: the connection string contains '=' and ';'.
  cat > /tmp/lambda-environment.json <<EOF
{"Variables":{$BEDROCK_VARS,"ConnectionStrings__DefaultConnection":"$DB_CONNECTION_STRING"}}
EOF
  aws lambda create-function --function-name "$FUNCTION" \
    --runtime dotnet10 \
    --handler Screenshots::Screenshots.ProcessScreenshotChunkFunction::FunctionHandler \
    --role "arn:aws:iam::$ACCOUNT:role/lambda" \
    --memory-size 512 \
    --timeout "$LAMBDA_TIMEOUT" \
    --environment file:///tmp/lambda-environment.json \
    --zip-file "fileb://$ZIP"
fi
