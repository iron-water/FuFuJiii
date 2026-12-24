package io.fufujiii.shizuku;

oneway interface IGrantResult {
    void onComplete(String operationId, int status);
}
